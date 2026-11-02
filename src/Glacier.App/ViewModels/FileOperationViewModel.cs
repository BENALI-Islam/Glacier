using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using Glacier.Core.Models;

namespace Glacier.App.ViewModels;

public sealed record TransferSpeedSample(double Seconds, double BytesPerSecond);

public sealed class FileOperationViewModel : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _cancel = new();
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private readonly string _verb;
    private readonly Func<double> _seconds;
    private readonly List<TransferSpeedSample> _speedSamples = [];
    private double _lastSampleTime, _bytesPerSecond, _transferStartTime, _lastReportClock;
    private long _lastSampleBytes;
    private bool _transferStarted;
    private OpProgress _progress;
    private bool _running = true, _cancelling;
    private string _result = string.Empty, _errors = string.Empty;

    public FileOperationViewModel(string verb, int count, string destination, Func<double>? elapsedSeconds = null)
    {
        _verb = verb;
        _seconds = elapsedSeconds ?? (() => _elapsed.Elapsed.TotalSeconds);
        Destination = destination;
        _progress = new OpProgress(0, count, null, Phase: "Preparing");
    }

    public CancellationToken Token => _cancel.Token;
    public string Title => IsRunning ? $"{_verb} {_progress.Total} item{(_progress.Total == 1 ? "" : "s")}" : _result;
    public string Destination { get; }
    public string CurrentItem => _progress.Current is null ? _progress.Phase ?? "Preparing" : Path.GetFileName(_progress.Current.Value);
    public string CurrentPath => _progress.Current?.Value ?? Destination;
    public bool HasTransferSpeed => _progress.TotalBytes is not null;
    public IReadOnlyList<TransferSpeedSample> SpeedSamples => _speedSamples;
    public double BytesPerSecond => _bytesPerSecond;
    public string TransferSpeedText => _speedSamples.Count == 0 ? "Measuring transfer speed…" :
        $"{EntryViewModel.FormatSize((long)_bytesPerSecond)}/s";
    public string SpeedScaleText => $"{EntryViewModel.FormatSize((long)Math.Max(1, _speedSamples.Select(sample => sample.BytesPerSecond).DefaultIfEmpty(0).Max()))}/s";
    public string SpeedHistoryText => _running ? "Transfer speed · last 60 seconds" : "Transfer speed · recent history";
    public bool IsRunning => _running;
    public bool CanCancel => _running && !_cancelling;
    public bool IsIndeterminate => _running && (_progress.TotalBytes is null || _progress.Phase == "Preparing");
    public double Percentage => !_running && _result == "Completed" ? 100 :
        _progress.TotalBytes is > 0 ? Math.Clamp(_progress.BytesCompleted * 100d / _progress.TotalBytes.Value, 0, 100) :
        _progress.Total > 0 ? Math.Clamp(_progress.Completed * 100d / _progress.Total, 0, 100) : 0;
    public string Detail => _cancelling && _running ? "Cancelling… keeping completed items and cleaning up the unfinished copy" :
        _progress.TotalBytes is not null
            ? $"{EntryViewModel.FormatSize(_progress.BytesCompleted)} of {EntryViewModel.FormatSize(_progress.TotalBytes.Value)} · {_progress.Completed} of {_progress.Total} items"
            : $"{_progress.Completed} of {_progress.Total} items · {_progress.Phase}";
    public string Timing
    {
        get
        {
            if (!_running) return "You can close this panel.";
            if (_bytesPerSecond <= 0 || _progress.TotalBytes is null)
                return "You can keep browsing while this finishes.";
            var seconds = Math.Max(0, _progress.TotalBytes.Value - _progress.BytesCompleted) / _bytesPerSecond;
            var remaining = seconds < 60 ? $"{Math.Ceiling(seconds):0} sec" : $"{Math.Ceiling(seconds / 60):0} min";
            return $"About {remaining} remaining";
        }
    }
    public string Errors => _errors;
    public bool HasErrors => _errors.Length > 0;

    public void Report(OpProgress progress)
    {
        if (!_running) return;
        _progress = progress;
        _lastReportClock = _seconds();
        SampleSpeed(progress.Phase == "Complete", progress.ElapsedSeconds ?? _lastReportClock);
        Notify();
    }

    // Called by the visible chart's timer too, so stalled transfers drop to zero
    // instead of keeping the last nonzero speed indefinitely.
    public void TickSpeed()
    {
        if (!_running || !HasTransferSpeed) return;
        var now = _progress.ElapsedSeconds is { } measured ? measured + _seconds() - _lastReportClock : _seconds();
        if (SampleSpeed(false, now)) Notify();
    }

    private bool SampleSpeed(bool force, double now)
    {
        if (!HasTransferSpeed) return false;
        if (!_transferStarted)
        {
            _transferStarted = true;
            // Coalescing can skip the first zero-byte report. Worker timestamps
            // start at transfer preparation, so retain that true zero baseline.
            _transferStartTime = _lastSampleTime = _progress.ElapsedSeconds is not null ? 0 : now;
            _lastSampleBytes = _progress.ElapsedSeconds is not null ? 0 : _progress.BytesCompleted;
            if (_progress.ElapsedSeconds is null) return false;
        }
        var interval = now - _lastSampleTime;
        if (interval <= 0 || (!force && interval < 0.25)) return false;
        if (force && _progress.BytesCompleted == _lastSampleBytes && interval < 0.25) return false;
        _bytesPerSecond = Math.Max(0, _progress.BytesCompleted - _lastSampleBytes) / interval;
        _speedSamples.Add(new TransferSpeedSample(now - _transferStartTime, _bytesPerSecond));
        _lastSampleTime = now;
        _lastSampleBytes = _progress.BytesCompleted;
        _speedSamples.RemoveAll(sample => sample.Seconds < now - _transferStartTime - 60);
        if (_speedSamples.Count > 241) _speedSamples.RemoveRange(0, _speedSamples.Count - 241);
        return true;
    }

    public void Cancel()
    {
        if (!CanCancel) return;
        _cancelling = true;
        _cancel.Cancel();
        Notify();
    }

    public void Finish(OpResult result)
    {
        if (!_running) return;
        if (_progress.BytesCompleted != _lastSampleBytes) SampleSpeed(true, _progress.ElapsedSeconds ?? _seconds());
        _running = false;
        _elapsed.Stop();
        _result = result.Cancelled ? "Cancelled" : result.Succeeded ? "Completed" : "Could not finish every item";
        if (result.Succeeded)
            _progress = _progress with { Completed = _progress.Total, Current = null, Phase = "Complete",
                BytesCompleted = _progress.TotalBytes ?? _progress.BytesCompleted };
        _errors = string.Join(Environment.NewLine, result.Errors);
        Notify();
    }

    private void Notify()
    {
        foreach (var property in new[] { nameof(Title), nameof(CurrentItem), nameof(CurrentPath), nameof(IsRunning),
                     nameof(CanCancel), nameof(IsIndeterminate), nameof(Percentage), nameof(Detail), nameof(Timing), nameof(Errors), nameof(HasErrors),
                     nameof(HasTransferSpeed), nameof(SpeedSamples), nameof(BytesPerSecond), nameof(TransferSpeedText), nameof(SpeedScaleText), nameof(SpeedHistoryText) })
            OnPropertyChanged(property);
    }

    public void Dispose() { if (_running) _cancel.Cancel(); _cancel.Dispose(); }
}

// A burst of small-file notifications must not queue hundreds of UI callbacks.
// Keep the newest snapshot and at most one pending delivery; Finish also reads Latest.
internal sealed class CoalescingOperationProgress(Action<OpProgress> report, SynchronizationContext? context = null) : IProgress<OpProgress>
{
    private readonly SynchronizationContext _context = context ?? SynchronizationContext.Current ?? new SynchronizationContext();
    private OpProgress? _latest;
    private int _pending;
    public OpProgress? Latest => Volatile.Read(ref _latest);
    public void Report(OpProgress value)
    {
        Volatile.Write(ref _latest, value);
        if (Interlocked.Exchange(ref _pending, 1) != 0) return;
        _context.Post(_ =>
        {
            Interlocked.Exchange(ref _pending, 0);
            if (Latest is { } latest) report(latest);
        }, null);
    }
}
