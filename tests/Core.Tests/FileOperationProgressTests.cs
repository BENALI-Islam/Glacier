using Glacier.App.ViewModels;
using Glacier.Core.Models;

namespace Glacier.Core.Tests;

public sealed class FileOperationProgressTests
{
    [Fact]
    public void SmallFileProgressBurstsQueueOneUiUpdateAndRetainTheLatestSnapshot()
    {
        var context = new QueuedContext();
        var received = new List<OpProgress>();
        var progress = new CoalescingOperationProgress(received.Add, context);
        for (var i = 0; i < 1000; i++) progress.Report(new OpProgress(i, 1000, null, i * 10, 10000, "Copying", i * 0.001));
        Assert.Single(context.Queue);
        Assert.Equal(999, progress.Latest!.Completed);
        context.Run();
        Assert.Equal(999, Assert.Single(received).Completed);
        progress.Report(new OpProgress(1000, 1000, null, 10000, 10000, "Complete", 1));
        Assert.Single(context.Queue);
        context.Run();
        Assert.Equal(1000, received[^1].Completed);
    }

    [Fact]
    public void CoalescedFirstReportUsesTheWorkersZeroByteBaseline()
    {
        using var model = new FileOperationViewModel("Copying", 1, "Destination");
        model.Report(new OpProgress(1, 1, null, 2_000_000, 2_000_000, "Complete", 0.5));
        model.Finish(new OpResult(true, false, []));
        Assert.Equal(4_000_000, model.BytesPerSecond);
        Assert.Single(model.SpeedSamples);
    }

    private sealed class QueuedContext : SynchronizationContext
    {
        public Queue<Action> Queue { get; } = new();
        public override void Post(SendOrPostCallback callback, object? state) => Queue.Enqueue(() => callback(state));
        public void Run() => Queue.Dequeue()();
    }

    [Fact]
    public void SpeedUsesWorkerTimestampsEvenWhenTheUiReceivesProgressLate()
    {
        double uiSeconds = 15;
        using var model = new FileOperationViewModel("Copying", 1, "Destination", () => uiSeconds);
        model.Report(new OpProgress(0, 1, null, 0, 10_000_000, "Copying", 0));
        uiSeconds = 30;
        model.Report(new OpProgress(0, 1, null, 2_000_000, 10_000_000, "Copying", 0.5));
        Assert.Equal(4_000_000, model.BytesPerSecond);
        uiSeconds = 30.5;
        model.TickSpeed();
        Assert.Equal(0, model.BytesPerSecond);
    }

    [Fact]
    public void SpeedUsesTransferBytesOverTimeAndFallsToZeroDuringAStall()
    {
        double seconds = 10;
        using var model = new FileOperationViewModel("Copying", 1, "Destination", () => seconds);
        model.Report(new OpProgress(0, 1, null, Phase: "Preparing"));
        Assert.False(model.HasTransferSpeed);
        seconds = 20;
        model.Report(new OpProgress(0, 1, null, 0, 20_000_000, "Copying"));
        seconds = 20.5;
        model.Report(new OpProgress(0, 1, null, 1_000_000, 20_000_000, "Copying"));
        Assert.Equal(2_000_000, model.BytesPerSecond);
        Assert.Equal(0.5, Assert.Single(model.SpeedSamples).Seconds);
        seconds = 21;
        model.TickSpeed();
        Assert.Equal(0, model.BytesPerSecond);
        Assert.Equal(2, model.SpeedSamples.Count);
        Assert.Equal(0, model.SpeedSamples[^1].BytesPerSecond);
    }

    [Fact]
    public void FastCopiesRetainTheirMeasuredSpeedAndCompletedHistory()
    {
        double seconds = 0;
        using var model = new FileOperationViewModel("Copying", 1, "Destination", () => seconds);
        model.Report(new OpProgress(0, 1, null, 0, 1000, "Copying"));
        seconds = 0.01;
        var completed = new OpProgress(1, 1, null, 1000, 1000, "Complete");
        model.Report(completed);
        seconds = 0.02;
        model.Report(completed); // Final snapshot applied after the posted callback.
        model.Finish(new OpResult(true, false, []));
        Assert.Equal(100_000, model.BytesPerSecond);
        Assert.Single(model.SpeedSamples);
        seconds = 2;
        model.TickSpeed();
        Assert.Equal(100_000, model.BytesPerSecond);
        Assert.Single(model.SpeedSamples);
    }

    [Fact]
    public void SpeedHistoryIsBoundedToTheLastMinute()
    {
        double seconds = 0;
        using var model = new FileOperationViewModel("Copying", 1, "Destination", () => seconds);
        model.Report(new OpProgress(0, 1, null, 0, 1_000_000, "Copying"));
        for (var i = 1; i <= 400; i++)
        {
            seconds = i * 0.25;
            model.Report(new OpProgress(0, 1, null, i * 1000, 1_000_000, "Copying"));
        }
        Assert.InRange(model.SpeedSamples.Count, 1, 241);
        Assert.All(model.SpeedSamples, sample => Assert.InRange(sample.Seconds, 40, 100));
        Assert.Equal(4000, model.BytesPerSecond);
    }
}
