using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Filee.App.Services;
using Filee.App.ViewModels;
using Filee.Core.Localization;

namespace Filee.App.Views;

/// <summary>Bottom-right progress stack. Visible exactly while ConversionService.ToastJobs is non-empty.</summary>
public partial class ToastWindow : Window
{
    private const int ScreenMargin = 0;
    private readonly List<JobViewModel> _tracked = [];
    private bool _folded;

    public ToastWindow()
    {
        InitializeComponent();
        Motion.Track(this);
        SizeChanged += (_, _) => PlaceBottomRight();
    }

    private ConversionService? _service;

    private async void OnRequestFormat(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is JobViewModel { CanRequestFormat: true } job)
            await Launcher.LaunchUriAsync(FormatRequest.Url(job.UnknownExtensions));
    }

    private async void OnGetFonts(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not JobViewModel { CanGetFonts: true } job)
            return;
        if (job.MissingFonts.Select(FontSources.Url).FirstOrDefault(uri => uri is not null) is { } source)
            await Launcher.LaunchUriAsync(source);
    }
    private bool _closed;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_service is not null)
            _service.ToastJobs.CollectionChanged -= OnJobsChanged;
        UntrackAll();
        _service = DataContext as ConversionService;
        if (_service is not null)
        {
            _service.ToastJobs.CollectionChanged += OnJobsChanged;
            SyncTracked();
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        if (_service is not null)
            _service.ToastJobs.CollectionChanged -= OnJobsChanged;
        UntrackAll();
        base.OnClosed(e);
    }

    private void OnToggleFold(object? sender, RoutedEventArgs e)
    {
        _folded = !_folded;
        UpdateFoldState();
        PlaceBottomRight();
    }

    private void SyncTracked()
    {
        UntrackAll();
        if (_service is null)
            return;
        foreach (var job in _service.ToastJobs)
        {
            job.PropertyChanged += OnJobPropertyChanged;
            _tracked.Add(job);
        }
    }

    private void UntrackAll()
    {
        foreach (var job in _tracked)
            job.PropertyChanged -= OnJobPropertyChanged;
        _tracked.Clear();
    }

    private void OnJobPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(JobViewModel.IsRunning) or nameof(JobViewModel.HasErrors) or nameof(JobViewModel.Status))
            Dispatcher.UIThread.Post(UpdateFoldState);
    }

    private void UpdateFoldState()
    {
        if (_closed || _service is not { } service)
            return;
        var count = service.ToastJobs.Count;
        if (count == 0)
            _folded = false;

        var showBar = count >= 2 || (_folded && count > 0);
        FoldBar.IsVisible = showBar;
        Jobs.IsVisible = !(_folded && count > 0);
        if (!showBar)
            return;

        var loc = AppHost.Get<ILocalizer>();
        var running = service.ToastJobs.Count(j => j.IsRunning);
        var failed = service.ToastJobs.Count(j => j.HasErrors);
        FoldSummaryText.Text = running > 0
            ? loc.Format("toast.running", running)
            : loc["toast.done"];
        FoldFailedText.IsVisible = failed > 0;
        FoldFailedText.Text = failed > 0 ? loc.Format("toast.failed_count", failed) : "";
        FoldButton.SetValue(Avalonia.Automation.AutomationProperties.NameProperty, _folded ? loc["toast.unfold"] : loc["toast.fold"]);
        if (Avalonia.Application.Current?.TryGetResource(_folded ? "Icon.ChevronUp" : "Icon.ChevronDown", null, out var icon) == true && icon is Avalonia.Media.Geometry g)
            FoldIcon.Data = g;
    }

    // After the change: showing the window inside CollectionChanged built the list with the new job already in it, and
    // the list then added it again, so one job had two cards (issue #60).
    private void OnJobsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            SyncTracked();
            UpdateFoldState();
            UpdateVisibility();
        });

    private void UpdateVisibility()
    {
        if (_closed || _service is not { } service)
            return;
        UpdateFoldState();
        if (service.ToastJobs.Count > 0 && !IsVisible)
        {
            Show();
            PlaceBottomRight();
        }
        else if (service.ToastJobs.Count == 0 && IsVisible)
        {
            _folded = false;
            Hide();
        }
    }

    private void PlaceBottomRight()
    {
        var screen = Screens.Primary;
        if (screen is null)
            return;
        var area = screen.WorkingArea;
        var scaling = screen.Scaling;
        var width = (int)Math.Ceiling(Bounds.Width * scaling);
        var height = (int)Math.Ceiling(Bounds.Height * scaling);
        Position = new PixelPoint(area.Right - width - ScreenMargin, area.Bottom - height - ScreenMargin);
    }
}
