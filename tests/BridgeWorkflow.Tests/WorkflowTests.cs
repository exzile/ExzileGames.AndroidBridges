using AndroidAnalyticsBridge.Interop;
using AndroidAppUpdateBridge.Interop;
using AndroidPlayGamesBridge.Interop;
using Moq;
using Xunit;

namespace BridgeWorkflow.Tests;

public class WorkflowTests
{
    [Theory]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, true, false)]
    public async Task CheckUpdates(bool downloaded, bool flexible, bool safe, bool deferred)
    {
        var bridge = new Mock<IAppUpdateBridge>(MockBehavior.Strict);
        bridge.Setup(x => x.CheckForUpdateAsync()).ReturnsAsync(new AppUpdateInfo(
            UpdateAvailability.UpdateAvailable, 5, 0, false, flexible, null) { IsDownloaded = downloaded });
        int offers = 0;
        var session = new FlexibleUpdateSession(bridge.Object);
        Assert.Equal(!deferred, await session.CheckAsync(() => safe, () => offers++));
        Assert.Equal(downloaded ? 1 : 0, offers);
        bridge.Verify(x => x.CheckForUpdateAsync(), Times.Once);
        bridge.VerifyNoOtherCalls(); // Ignoring the ready prompt must leave the update downloaded.
    }

    [Fact]
    public async Task NewDownloadSignalsReadyOnce()
    {
        var bridge = new Mock<IAppUpdateBridge>();
        bridge.Setup(x => x.CheckForUpdateAsync()).ReturnsAsync(new AppUpdateInfo(
            UpdateAvailability.UpdateAvailable, 2, 0, false, true, null));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bridge.Setup(x => x.StartFlexibleUpdateAsync(It.IsAny<IProgress<FlexibleUpdateProgress>>()))
            .Returns(async (IProgress<FlexibleUpdateProgress> progress) =>
            {
                progress.Report(new(1, 20, false));
                progress.Report(new(20, 20, true));
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(3));
                return new AppUpdateResult(true, false, null);
            });
        var session = new FlexibleUpdateSession(bridge.Object);
        Assert.True(await session.CheckAsync(() => true, () => ready.SetResult()));
        bridge.Verify(x => x.CompleteFlexibleUpdate(), Times.Never);
    }

    [Theory]
    [InlineData(UpdateAvailability.UpdateNotAvailable)]
    [InlineData(UpdateAvailability.Unknown)]
    [InlineData(UpdateAvailability.InProgress)]
    public async Task AvailabilityAloneCannotStartAnIneligibleDownload(UpdateAvailability availability)
    {
        var bridge = new Mock<IAppUpdateBridge>(MockBehavior.Strict);
        bridge.Setup(x => x.CheckForUpdateAsync()).ReturnsAsync(new AppUpdateInfo(availability, 2, 0, false, true, null));
        var session = new FlexibleUpdateSession(bridge.Object);
        Assert.True(await session.CheckAsync(() => true, () => Assert.Fail("Unexpected restart prompt")));
        bridge.Verify(x => x.CheckForUpdateAsync(), Times.Once);
        bridge.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task FailedAvailabilityCheckDoesNotOfferRestart()
    {
        var bridge = new Mock<IAppUpdateBridge>(MockBehavior.Strict);
        bridge.Setup(x => x.CheckForUpdateAsync()).ReturnsAsync(new AppUpdateInfo(
            UpdateAvailability.Unknown, 0, 0, false, false, "offline"));
        var session = new FlexibleUpdateSession(bridge.Object);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.CheckAsync(() => true, () => Assert.Fail("Unexpected restart prompt")));
    }

    [Fact]
    public async Task RestartRequiresSuccessfulSaveAndAStillSafeScreen()
    {
        var bridge = new Mock<IAppUpdateBridge>();
        var session = new FlexibleUpdateSession(bridge.Object);
        await Assert.ThrowsAsync<IOException>(() => session.CompleteAsync(() => true, () => Task.FromException(new IOException())));
        bool safe = true;
        await session.CompleteAsync(() => safe, () => { safe = false; return Task.CompletedTask; });
        bridge.Verify(x => x.CompleteFlexibleUpdate(), Times.Never);
        await session.CompleteAsync(() => true, () => Task.CompletedTask);
        bridge.Verify(x => x.CompleteFlexibleUpdate(), Times.Once);
    }

    sealed class MemoryStore : IConsentMilestoneStore
    {
        readonly HashSet<string> pending = [], sent = [];
        public bool WasSent(string name) => sent.Contains(name);
        public IEnumerable<string> Pending() => pending;
        public void Queue(string name) => pending.Add(name);
        public void Finish(string name, bool reported)
        {
            pending.Remove(name);
            if (reported) sent.Add(name);
        }
    }

    [Fact]
    public void ConsentQueueSurvivesRestartAndDeduplicatesReports()
    {
        var analytics = new Mock<IAnalyticsBridge>();
        var store = new MemoryStore();
        var first = new ConsentMilestones(analytics.Object, store);
        first.Report("first");
        first.ApplyConsent(null);
        analytics.Verify(x => x.LogEvent("first", null), Times.Never);
        var restarted = new ConsentMilestones(analytics.Object, store);
        restarted.ApplyConsent(true);
        Parallel.For(0, 20, _ => restarted.Report("first"));
        analytics.Verify(x => x.LogEvent("first", null), Times.Once);
        Assert.Empty(store.Pending());
    }

    [Fact]
    public void DenialClearsPendingAndDropsNewMilestones()
    {
        var analytics = new Mock<IAnalyticsBridge>();
        var store = new MemoryStore();
        var flow = new ConsentMilestones(analytics.Object, store);
        flow.Report("pending");
        flow.ApplyConsent(false);
        flow.Report("denied");
        flow.ApplyConsent(true);
        Assert.Empty(store.Pending());
        analytics.Verify(x => x.LogEvent(It.IsAny<string>(), null), Times.Never);
    }

    [Fact]
    public void RevocationStopsNewEventsAndPreservesDeliveredHistory()
    {
        var analytics = new Mock<IAnalyticsBridge>();
        var store = new MemoryStore();
        var flow = new ConsentMilestones(analytics.Object, store);
        flow.ApplyConsent(true);
        flow.Report("known");
        flow.ApplyConsent(false);
        flow.Report("after_revocation");
        flow.ApplyConsent(true);
        flow.Report("known");
        analytics.Verify(x => x.LogEvent("known", null), Times.Once);
        analytics.Verify(x => x.LogEvent("after_revocation", null), Times.Never);
    }

    [Fact]
    public void FailedAnalyticsDispatchIsRetried()
    {
        var analytics = new Mock<IAnalyticsBridge>();
        analytics.SetupSequence(x => x.LogEvent("backup", null)).Throws(new IOException()).Pass();
        var store = new MemoryStore();
        var flow = new ConsentMilestones(analytics.Object, store);
        flow.ApplyConsent(true);
        Assert.Throws<IOException>(() => flow.Report("backup"));
        Assert.Contains("backup", store.Pending());
        flow.ApplyConsent(true);
        Assert.True(store.WasSent("backup"));
    }

    [Fact]
    public async Task AchievementsSkipUnknownRetryFailuresAndFollowAccountChanges()
    {
        var bridge = new Mock<IPlayGamesBridge>();
        string player = "a";
        bridge.Setup(x => x.GetCurrentPlayerAsync()).ReturnsAsync(() => new PlayerInfo(true, player, null, null, null, null));
        bridge.SetupSequence(x => x.UnlockAchievementAsync("play-first"))
            .ReturnsAsync(new OperationResult(false, "offline"))
            .ReturnsAsync(new OperationResult(true, null))
            .ReturnsAsync(new OperationResult(true, null));
        var reporter = new AchievementReporter(bridge.Object);
        Task<bool> Report() => reporter.ReportAsync(["unknown", "first", "first"], key => key == "first" ? "play-first" : null);
        Assert.False(await Report());
        Assert.True((await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(Report)))).All(v => v));
        bridge.Verify(x => x.UnlockAchievementAsync("play-first"), Times.Exactly(2));
        player = "b";
        Assert.True(await Report());
        bridge.Verify(x => x.UnlockAchievementAsync("play-first"), Times.Exactly(3));
        bridge.Verify(x => x.UnlockAchievementAsync("unknown"), Times.Never);
    }
}
