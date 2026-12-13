using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Services;
using Xunit;

namespace RemoteAppManager.Tests;

public class ErrorJournalTests
{
    private static readonly DateTimeOffset StartUtc = new(2026, 10, 25, 5, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task HostsDeferredByRunningWmiQuery_DoNotFloodJournal()
    {
        var journal = new ErrorJournal(new FakeTimeProvider(StartUtc));
        var runner = new HostQueryRunner(2, TimeSpan.FromMinutes(1));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var timeout = await Assert.ThrowsAsync<TimeoutException>(() => runner.RunAsync(
                "1c:slow", "slow", () =>
                {
                    release.Task.GetAwaiter().GetResult();
                    return 0;
                }, TimeSpan.FromMilliseconds(50), CancellationToken.None, isolateFailure: true, background: true));

            Assert.True(journal.TryReportHostQueryFailure(ErrorHints.AreaProcess, "slow", timeout));
            foreach (string host in new[] { "host2", "host3", "host4" })
            {
                var deferred = await Assert.ThrowsAsync<HostQuerySkippedException>(() => runner.RunAsync(
                    $"1c:{host}", host, () => 0, TimeSpan.FromSeconds(1), CancellationToken.None,
                    isolateFailure: true, background: true));
                Assert.False(journal.TryReportHostQueryFailure(ErrorHints.AreaProcess, host, deferred));
            }

            Assert.Equal("slow", Assert.Single(journal.Snapshot()).Target);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public void Report_SameAreaAndTarget_UpdatesExistingEntry()
    {
        var time = new FakeTimeProvider(StartUtc);
        var journal = new ErrorJournal(time);

        journal.Report(ErrorHints.AreaHost, "host01", "first message");
        time.Advance(TimeSpan.FromMinutes(5));
        journal.Report(ErrorHints.AreaHost, "host01", "second message");

        var entry = Assert.Single(journal.Snapshot());
        Assert.Equal(2, entry.Count);
        Assert.Equal(StartUtc.UtcDateTime, entry.FirstUtc);
        Assert.Equal(StartUtc.AddMinutes(5).UtcDateTime, entry.LastUtc);
        Assert.Equal("second message", entry.Message);
    }

    [Fact]
    public void Resolve_ThenReportSameKey_StartsNewEntry()
    {
        var time = new FakeTimeProvider(StartUtc);
        var journal = new ErrorJournal(time);
        journal.Report(ErrorHints.AreaHost, "host01", "first message");

        time.Advance(TimeSpan.FromMinutes(5));
        journal.Resolve(ErrorHints.AreaHost, "host01");

        var resolved = Assert.Single(journal.Snapshot());
        Assert.Equal(StartUtc.AddMinutes(5).UtcDateTime, resolved.ResolvedUtc);

        time.Advance(TimeSpan.FromMinutes(5));
        journal.Report(ErrorHints.AreaHost, "host01", "new failure");

        var reopened = Assert.Single(journal.Snapshot());
        Assert.Equal(1, reopened.Count);
        Assert.Equal(StartUtc.AddMinutes(10).UtcDateTime, reopened.FirstUtc);
        Assert.Equal(StartUtc.AddMinutes(10).UtcDateTime, reopened.LastUtc);
        Assert.Equal("new failure", reopened.Message);
        Assert.Null(reopened.ResolvedUtc);
    }

    [Fact]
    public void ResolveAllExcept_ResolvesOnlyNonFailingTargetsInArea()
    {
        var time = new FakeTimeProvider(StartUtc);
        var journal = new ErrorJournal(time);
        journal.Report(ErrorHints.AreaBroker, "broker01", "failed");
        journal.Report(ErrorHints.AreaBroker, "broker02", "failed");
        journal.Report(ErrorHints.AreaHost, "host01", "failed");
        time.Advance(TimeSpan.FromMinutes(5));

        journal.ResolveAllExcept(ErrorHints.AreaBroker, new HashSet<string> { "broker02" });

        var entries = journal.Snapshot().ToDictionary(entry => entry.Target);
        Assert.Equal(StartUtc.AddMinutes(5).UtcDateTime, entries["broker01"].ResolvedUtc);
        Assert.Null(entries["broker02"].ResolvedUtc);
        Assert.Null(entries["host01"].ResolvedUtc);
    }

    [Fact]
    public void ActiveCount_CountsOnlyUnresolvedEntries()
    {
        var journal = new ErrorJournal(new FakeTimeProvider(StartUtc));
        journal.Report(ErrorHints.AreaHost, "host01", "failed");
        journal.Report(ErrorHints.AreaHost, "host02", "failed");
        journal.Report(ErrorHints.AreaBroker, "broker01", "failed");

        journal.Resolve(ErrorHints.AreaHost, "host02");

        Assert.Equal(2, journal.ActiveCount);
    }

    [Fact]
    public void Snapshot_OrdersOpenFirstAndEachGroupByLastUtcDescending()
    {
        var time = new FakeTimeProvider(StartUtc);
        var journal = new ErrorJournal(time);
        journal.Report(ErrorHints.AreaHost, "resolved-old", "failed");
        journal.Resolve(ErrorHints.AreaHost, "resolved-old");
        time.Advance(TimeSpan.FromMinutes(1));
        journal.Report(ErrorHints.AreaHost, "open-old", "failed");
        time.Advance(TimeSpan.FromMinutes(1));
        journal.Report(ErrorHints.AreaHost, "resolved-new", "failed");
        journal.Resolve(ErrorHints.AreaHost, "resolved-new");
        time.Advance(TimeSpan.FromMinutes(1));
        journal.Report(ErrorHints.AreaHost, "open-new", "failed");

        var targets = journal.Snapshot().Select(entry => entry.Target);

        Assert.Equal(["open-new", "open-old", "resolved-new", "resolved-old"], targets);
    }

    [Fact]
    public void Snapshot_RemovesResolvedEntriesOlderThanTwentyFourHours()
    {
        var time = new FakeTimeProvider(StartUtc);
        var journal = new ErrorJournal(time);
        journal.Report(ErrorHints.AreaHost, "resolved", "failed");
        journal.Resolve(ErrorHints.AreaHost, "resolved");
        journal.Report(ErrorHints.AreaHost, "open", "failed");
        time.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));

        var entry = Assert.Single(journal.Snapshot());

        Assert.Equal("open", entry.Target);
        Assert.Null(entry.ResolvedUtc);
    }

    [Fact]
    public void Report_MoreThanOneHundredEntries_DropsOldestResolvedFirst()
    {
        var time = new FakeTimeProvider(StartUtc);
        var journal = new ErrorJournal(time);
        for (int i = 0; i < 5; i++)
        {
            journal.Report(ErrorHints.AreaHost, $"open-{i:D2}", "failed");
            time.Advance(TimeSpan.FromMinutes(1));
        }

        for (int i = 0; i < 96; i++)
        {
            string target = $"resolved-{i:D2}";
            journal.Report(ErrorHints.AreaHost, target, "failed");
            journal.Resolve(ErrorHints.AreaHost, target);
            time.Advance(TimeSpan.FromMinutes(1));
        }

        var snapshot = journal.Snapshot();

        Assert.Equal(100, snapshot.Count);
        Assert.DoesNotContain(snapshot, entry => entry.Target == "resolved-00");
        Assert.Contains(snapshot, entry => entry.Target == "resolved-01");
        Assert.Contains(snapshot, entry => entry.Target == "open-00" && entry.ResolvedUtc == null);
    }

    [Theory]
    [InlineData("На lab-s-ts-brok02.example.int не развернуты службы удаленных рабочих столов.")]
    [InlineData("A Remote Desktop Services deployment does not exist")]
    public void ErrorHints_ForMissingDeployment_MentionsScheduler(string message)
    {
        string hint = ErrorHints.For(ErrorHints.AreaBroker, message);

        Assert.Contains("планировщик", hint);
    }

    [Fact]
    public void ErrorHints_ForAccessDenied_MentionsAdministrators()
    {
        string hint = ErrorHints.For(ErrorHints.AreaHost, "Отказано в доступе");

        Assert.Contains("Администраторы", hint);
    }

    [Fact]
    public void ErrorHints_ForBrokerTimeout_MentionsRemoteDesktopManagement()
    {
        string hint = ErrorHints.For(ErrorHints.AreaBroker, "скрипт на брокере не завершился за 120 с");

        Assert.Contains("Remote Desktop Management", hint);
    }

    [Fact]
    public void ErrorHints_ForUnknownHostError_ReturnsGenericHint()
    {
        string hint = ErrorHints.For(ErrorHints.AreaHost, "неизвестная ошибка");

        Assert.False(string.IsNullOrWhiteSpace(hint));
    }

    private sealed class FakeTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan value) => _utcNow += value;
    }
}
