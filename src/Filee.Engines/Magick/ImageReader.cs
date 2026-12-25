// Reads source images with ImageMagick, handling the formats that need more than "open the file": camera RAW
// (LibRaw settings), layered PSD/PSB/XCF (one flattened picture instead of one file per layer) and Windows
// metafiles (rendered at the preset's DPI), APNG (Filee's own reader composes the frames) and uncompressed DICOM
// (Filee's own reader, as ImageMagick's Q8 build reads only 8-bit DICOM), FITS (Filee's own reader, stretched and
// debayered as the preset says), the photo of an iPhone LIVP and the icon of a Windows
// program. Used by every engine that takes a raster image as input.

using System.Buffers.Binary;
using Filee.Core.Formats;
using Filee.Core.Presets;
using Filee.Engines.Wic;
using ImageMagick;
using ImageMagick.Formats;

namespace Filee.Engines.Magick;

/// <summary>Opens images for conversion.</summary>
internal static class ImageReader
{
    /// <summary>Smallest density metafiles are rendered at, so EMF/WMF output is never blurry.</summary>
    private const int MinimumMetafileDpi = 150;

    /// <summary>
    /// Reads <paramref name="path"/> as format <paramref name="formatId"/>. Layered formats come back as a single,
    /// flattened image; other multi-frame formats (TIFF pages, GIF frames, ICO sizes) keep all frames.
    /// </summary>
    /// <param name="cancellationToken">Stops the merge of a GIMP file between rows or the Windows TIFF fallback between pages.</param>
    public static MagickImageCollection Read(string path, string formatId, Preset preset,
        CancellationToken cancellationToken = default)
    {
        if (formatId == "apng")
            return Apng.Read(path);
        if (formatId == "dcm" && Dicom.TryRead(path) is { } scan)
            return scan;
        if (formatId == "livp")
            return ReadLivePhoto(path, preset);
        if (formatId == FormatRegistry.Program)
            return ReadPackaged(ProgramIcon.Read(path), "ico", preset);
        if (formatId == "fits")
            return [FitsRendering.ToMagick(Fits.Read(path), preset.Image.FitsDebayer)];

        var images = new MagickImageCollection();
        var settings = Settings(formatId, preset);
        try
        {
            images.Read(path, settings);
            if (formatId == "dds")
                DdsChannelOrder.Correct(path, images);
            if (formatId == "raw")
                RawTone.ToSrgb(images);
        }
        catch (MagickException ex) when (formatId == "tiff" && IsTiffStripReadError(ex.Message))
        {
            images.Dispose();
            if (!OperatingSystem.IsWindows())
                throw;

            // Some TIFFs (including large map rasters) have strips that libtiff rejects but Windows can decode.
            // Keep the normal reader for all other TIFFs, and never treat a partial set of pages as success.
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return WicImageReader.ReadTiff(path, cancellationToken);
            }
            catch (Exception fallback) when (fallback is InvalidDataException or InvalidOperationException or MagickException
                or System.Runtime.InteropServices.COMException)
            {
                throw new InvalidOperationException(
                    ex.Message + " Windows TIFF fallback also failed: " + fallback.Message,
                    new AggregateException(ex, fallback));
            }
        }
        catch (MagickException ex) when (formatId == "dcm")
        {
            images.Dispose();
            throw new InvalidOperationException(
                "This DICOM image is compressed in a way Filee can't read (more than 8 bits per sample, or an unusual " +
                "compression). Export it uncompressed from the viewing software and try again. (" + ex.Message + ")", ex);
        }
        catch (MagickException ex) when (formatId == "xcf")
        {
            images.Dispose();
            throw new InvalidOperationException(
                "This GIMP file can't be read. Filee reads 8-bit XCF files saved without \"better but slower compression\"; " +
                "in GIMP, export the picture as PNG or PSD instead. (" + ex.Message + ")", ex);
        }
        catch (MagickException ex) when (formatId == "gif" && IsColormapIndexError(ex.Message))
        {
            // A GIF's pixels can reference colour indexes past its colour table: browsers still show it, ImageMagick
            // rejects it (InvalidColormapIndex). Pad every colour table with black so each index has an entry.
            images.Dispose();
            var repaired = RepairColourTables(File.ReadAllBytes(path));
            if (repaired is null)
                throw;
            MagickImageCollection? again = null;
            try
            {
                again = new MagickImageCollection();
                again.Read(repaired, settings);
                return again;
            }
            catch
            {
                again?.Dispose();
                throw;
            }
        }
        catch
        {
            images.Dispose();
            throw;
        }

        // The metafile was rendered at this density, but ImageMagick doesn't record it on the image: without it,
        // an EMF placed in a PDF would come out at 96 dpi instead of its real size.
        if (formatId is "emf" or "wmf" && settings.Density is { } density)
        {
            foreach (var image in images)
                image.Density = density;
        }

        // A MIFF palette image keeps its transparency per pixel while its palette says opaque, so writers that store a
        // palette (PNG) would lose it: make it direct colour with the pixels' own alpha.
        if (formatId == "miff")
        {
            foreach (var image in images.Where(i => i.ClassType == ClassType.Pseudo && i.HasAlpha))
            {
                var rgba = PixelBytes.Read(image, PixelMapping.RGBA)!;
                image.ClassType = ClassType.Direct;
                image.ImportPixels(rgba, new PixelImportSettings(image.Width, image.Height, StorageType.Char, PixelMapping.RGBA));
            }
        }

        if (formatId == "xcf" && images.Count > 0)
        {
            var flat = FlattenXcf(images, XcfCanvasSize(path));
            images.Dispose();
            return [flat];
        }
        return images;
    }

    /// <summary>Only retry strip decoding failures, not resource limits or unrelated conversion errors.</summary>
    internal static bool IsTiffStripReadError(string message) =>
        message.Contains("TIFFFillStrip", StringComparison.OrdinalIgnoreCase)
        || message.Contains("TIFFReadEncodedStrip", StringComparison.OrdinalIgnoreCase)
        || message.Contains("Read error on strip", StringComparison.OrdinalIgnoreCase);

    /// <summary>The photo (JPEG or HEIC) of a LIVP, read from the package without unpacking it.</summary>
    private static MagickImageCollection ReadLivePhoto(string path, Preset preset)
    {
        var (data, format) = Media.LivePhotoSource.ReadStill(path);
        return ReadPackaged(data, format, preset);
    }

    /// <summary>A picture taken out of a package in memory, in <paramref name="format"/>.</summary>
    private static MagickImageCollection ReadPackaged(byte[] data, string format, Preset preset)
    {
        var settings = Settings(format, preset);
        settings.Format = ImageEncoder.ToMagickFormat(format);
        var images = new MagickImageCollection();
        try
        {
            images.Read(data, settings);
            return images;
        }
        catch
        {
            images.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Photoshop keeps a TIFF's layers in tag 37724 beside the flattened picture; read as frames they'd each become a
    /// file or a page (#2508). This reads the picture and the real pages only. Other formats ignore the define.
    /// </summary>
    internal static MagickReadSettings WithoutTiffLayers(MagickReadSettings? settings = null)
    {
        settings ??= new MagickReadSettings();
        settings.SetDefine(MagickFormat.Tiff, "ignore-layers", "true");
        return settings;
    }

    /// <summary>Read settings per source format.</summary>
    internal static MagickReadSettings Settings(string formatId, Preset preset)
    {
        var settings = new MagickReadSettings();
        if (ImageEncoder.ExplicitCoder.Contains(formatId))
            settings.Format = ImageEncoder.ToMagickFormat(formatId);
        switch (formatId)
        {
            case "raw":
                // LibRaw decodes every camera format; forcing the DNG coder also covers extensions ImageMagick doesn't
                // register (.srw) and ".raw", which ImageMagick would otherwise read as headerless pixel data.
                // LibRaw doesn't rotate (ImageMagick records the orientation), so ApplyOptions' AutoOrient turns it.
                settings.Format = MagickFormat.Dng;
                settings.SetDefines(new DngReadDefines
                {
                    UseCameraWhiteBalance = true,
                    UseAutoWhiteBalance = false,
                    OutputColor = DngOutputColor.SRGB,
                    InterpolationQuality = DngInterpolation.Ahd,
                    DisableAutoBrightness = false,
                });
                break;
            case "psd":
            case "psb":
                // Frame 0 is Photoshop's composite of all visible layers (ImageMagick builds it from the layers when a
                // file was saved without "maximize compatibility"); asking for that frame only skips decoding layers.
                settings.FrameIndex = 0;
                settings.FrameCount = 1;
                break;
            case "tiff":
                WithoutTiffLayers(settings);
                break;
            case "emf":
            case "wmf":
                var dpi = Math.Max(MinimumMetafileDpi, Math.Clamp(preset.Pdf.RenderDpi, 36, 1200));
                settings.Density = new Density(dpi, dpi, DensityUnit.PixelsPerInch);
                settings.BackgroundColor = MagickColors.Transparent;
                break;
        }
        return settings;
    }

    /// <summary>
    /// Composites GIMP layers onto a canvas of the document's size. ImageMagick returns the layers bottom-up with
    /// their offsets, blend mode as compose operator and hidden layers marked <see cref="CompositeOperator.No"/>, but
    /// not the canvas size, which comes from the file header.
    /// </summary>
    private static MagickImage FlattenXcf(MagickImageCollection layers, (uint Width, uint Height)? canvasSize)
    {
        var (width, height) = canvasSize ?? (layers[0].Page.Width is > 0 ? layers[0].Page.Width : layers[0].Width,
                                             layers[0].Page.Height is > 0 ? layers[0].Page.Height : layers[0].Height);
        var canvas = new MagickImage(MagickColors.Transparent, width, height);
        foreach (var layer in layers)
        {
            if (layer.Compose == CompositeOperator.No)
                continue; // hidden layer
            var compose = layer.Compose == CompositeOperator.Undefined ? CompositeOperator.Over : layer.Compose;
            canvas.Composite(layer, layer.Page.X, layer.Page.Y, compose);
        }
        canvas.Page = new MagickGeometry(0, 0, width, height);
        if (layers[0].ColorType is ColorType.Grayscale or ColorType.GrayscaleAlpha)
            canvas.ColorType = ColorType.GrayscaleAlpha;
        return canvas;
    }

    /// <summary>Width and height of an XCF document ("gimp xcf " magic, version, NUL, then two big-endian uint32).</summary>
    internal static (uint Width, uint Height)? XcfCanvasSize(string path)
    {
        Span<byte> header = stackalloc byte[22];
        using var stream = File.OpenRead(path);
        if (stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length
            || !header[..9].SequenceEqual("gimp xcf "u8))
            return null;
        var width = BinaryPrimitives.ReadUInt32BigEndian(header[14..]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(header[18..]);
        return width is > 0 and <= 131_072 && height is > 0 and <= 262_144 && (ulong)width * height <= 536_870_912 ? (width, height) : null;
    }

    /// <summary>ImageMagick's colormap error: pixel indexes past the end of a GIF colour table.</summary>
    private static bool IsColormapIndexError(string message) =>
        message.Replace(" ", "", StringComparison.Ordinal).Contains("ColormapIndex", StringComparison.OrdinalIgnoreCase); // "InvalidColormapIndex" or "invalid colormap index"

    /// <summary>
    /// A copy of <paramref name="gif"/> with every colour table padded to 256 black entries, so indexes past a
    /// table's end resolve to black instead of InvalidColormapIndex; null when the file is not a GIF it can walk.
    /// </summary>
    private static byte[]? RepairColourTables(byte[] gif)
    {
        if (gif.Length < 13 || !IsGif(gif)) return null;
        var packed = gif[10];
        var hasGlobal = (packed & 0x80) != 0;
        var globalEnd = hasGlobal ? 13 + 3 * (2 << (packed & 7)) : 13;
        if (globalEnd > gif.Length) return null;

        using var result = new MemoryStream(gif.Length + 768);
        result.Write(gif, 0, 10);
        result.WriteByte(hasGlobal ? (byte)(packed | 0x07) : packed); // 256 entries
        result.Write(gif, 11, 2);
        if (hasGlobal)
            WritePaddedTable(result, gif, 13, globalEnd);

        var i = globalEnd;
        while (i < gif.Length)
        {
            var marker = gif[i++];
            if (marker == 0x3B)
            {
                result.WriteByte(0x3B); // trailer
                break;
            }
            if (marker == 0x21) // extension: label + sub-blocks
            {
                if (i >= gif.Length) return null;
                result.WriteByte(0x21);
                result.WriteByte(gif[i++]);
                if (!CopySubBlocks(result, gif, ref i)) return null;
            }
            else if (marker == 0x2C) // image descriptor + optional local colour table + data
            {
                if (i + 9 > gif.Length) return null;
                result.Write(gif, i - 1, 9); // through the last size byte
                var localPacked = gif[i + 8];
                var hasLocal = (localPacked & 0x80) != 0;
                result.WriteByte(hasLocal ? (byte)(localPacked | 0x07) : localPacked); // 256 entries
                i += 9;
                if (hasLocal)
                {
                    var localEnd = i + 3 * (2 << (localPacked & 7));
                    if (localEnd > gif.Length) return null;
                    WritePaddedTable(result, gif, i, localEnd);
                    i = localEnd;
                }
                if (i >= gif.Length) return null;
                result.WriteByte(gif[i++]); // LZW minimum code size
                if (!CopySubBlocks(result, gif, ref i)) return null;
            }
            else return null; // not a GIF stream we can repair
        }
        return result.ToArray();
    }

    private static void WritePaddedTable(MemoryStream result, byte[] gif, int tableStart, int tableEnd)
    {
        var entries = (tableEnd - tableStart) / 3;
        result.Write(gif, tableStart, 3 * entries);
        result.Write(new byte[3 * (256 - entries)], 0, 3 * (256 - entries)); // missing entries are opaque black
    }

    private static bool CopySubBlocks(MemoryStream result, byte[] gif, ref int i)
    {
        while (true)
        {
            if (i >= gif.Length) return false;
            var length = gif[i++];
            result.WriteByte((byte)length);
            if (length == 0) return true;
            if (i + length > gif.Length) return false;
            result.Write(gif, i, length);
            i += length;
        }
    }

    private static bool IsGif(byte[] gif) =>
        gif.Length >= 6 && (gif.AsSpan(0, 6).SequenceEqual("GIF87a"u8) || gif.AsSpan(0, 6).SequenceEqual("GIF89a"u8));
}
