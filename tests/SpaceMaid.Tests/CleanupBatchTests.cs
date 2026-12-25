using System.IO;
using SpaceMaid.App;
using SpaceMaid.Core.Analysis;
using SpaceMaid.Core.Scanning;
using Xunit;

namespace SpaceMaid.Tests;

public sealed class CleanupBatchTests
{
    private readonly FileOperations _operations = new();

    [Theory]
    [Trait("Stage", "System")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApprovedAdministratorRetryRechecksBuildActivityBeforeCallingWindowsAgain(bool becameActive)
    {
        using var fixture = new TestDirectory();
        var project = CreateProject(fixture.Path, "retry", 'r', 4096);
        using var permissions = new RecyclePermissionFixture(project.Output);
        var scan = await new VolumeScanner().ScanAsync(fixture.Path, preferFast: false);
        var plan = await _operations.PrepareCleanupAsync(scan, DeveloperOpportunityFixture.Find(scan), discover: DeveloperOpportunityFixture.Find);
        Assert.True(plan.CanExecute);
        var journal = new CleanupExecutionJournal(_ => { }, _ => { }, () => false);
        var events = new List<string>();
        int offers = 0;
        string? recycledPath = null;
        try
        {
            var result = await CleanupBatch.ExecuteInteractiveJournaledAsync(plan, 0, new InlineProgress(_ => { }), default,
                (name, _) => events.Add(name), new Dictionary<string, WorktreeCleanupPolicy>(), DeveloperOpportunityFixture.Find,
                _operations, journal, (target, _) =>
                {
                    Assert.Equal(project.Output, target.Path);
                    Assert.Equal(project.Content, File.ReadAllText(project.File));
                    offers++;
                    // Restore permissions so the second real Shell call can finish
                    // on the test desktop without showing a UAC prompt.
                    permissions.Dispose();
                    if (becameActive) File.SetLastWriteTimeUtc(project.File, DateTime.UtcNow);
                    return Task.FromResult(true);
                });
            recycledPath = Assert.Single(result.Locations).Recycle?.RecycledPath;
            Assert.Equal(1, offers);
            Assert.Equal(becameActive ? 1 : 2, events.Count(name => name == "recycle-native-start"));
            Assert.Equal(becameActive ? 0 : 1, result.RecycledCount);
            if (!becameActive)
            {
                Assert.NotNull(recycledPath);
                Assert.Equal(project.Content, File.ReadAllText(Path.Join(recycledPath, Path.GetFileName(project.File))));
            }
        }
        finally { if (recycledPath is not null) DeletionTests.RestoreFixture(recycledPath, project.Output); }
        Assert.Equal(project.Content, File.ReadAllText(project.File));
        Assert.Equal(project.SourceContent, File.ReadAllText(project.Source));
    }

    [Fact]
    public void ReviewAgainRequiresAnExplicitUntouchedValidationFailure()
    {
        var location = new Opportunity(0, "Fixture", "Fixture", @"G:\owned-fixture\bin", 1, 1, "", "", "", false);
        foreach (var outcome in Enum.GetValues<CleanupOutcome>())
        foreach (bool attempted in new[] { false, true })
        {
            var result = new CleanupBatchResult([new(location, outcome, "Fixture", attempted)], null, "Validation unavailable")
            { ValidationFailedBeforeExecution = true };
            Assert.Equal(!attempted && outcome is CleanupOutcome.Skipped or CleanupOutcome.NotProcessed, result.CanReviewAgain);
            Assert.False((result with { ValidationFailedBeforeExecution = false }).CanReviewAgain);
        }
    }

    [Fact]
    public async Task CancelledPreExecutionValidationCanBeReviewedAgainWithoutClaimingPartialMutation()
    {
        using var fixture = new TestDirectory();
        var project = CreateProject(fixture.Path, "validation-cancelled", 'v', 4096);
        var scan = await new VolumeScanner().ScanAsync(fixture.Path, preferFast: false);
        var plan = await _operations.PrepareCleanupAsync(scan, OpportunityDetector.Find(scan), discover: DeveloperOpportunityFixture.Find);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var result = await _operations.ExecuteCleanupAsync(plan, 0, new InlineProgress(_ => { }), cancellation.Token,
            (_, _) => { }, discover: DeveloperOpportunityFixture.Find);
        Assert.True(result.CanReviewAgain);
        Assert.Contains("No cleanup started", result.Summary);
        Assert.DoesNotContain("removed", result.Summary);
        Assert.All(result.Locations, item => Assert.False(item.Attempted));
        Assert.Equal(project.Content, File.ReadAllText(project.File));
    }

    [Fact]
    [Trait("Stage", "System")]
    public async Task JunctionAddedAfterConfirmationSkipsOnlyItsFolderAndRecyclesTheIndependentFixture()
    {
        using var fixture = new TestDirectory(); using var outside = new TestDirectory();
        var bad = CreateProject(fixture.Path, "linked", 'a', 4096);
        var good = CreateProject(fixture.Path, "ready", 'b', 8192);
        var scan = await new VolumeScanner().ScanAsync(fixture.Path, preferFast: false);
        var plan = await _operations.PrepareCleanupAsync(scan, DeveloperOpportunityFixture.Find(scan), discover: DeveloperOpportunityFixture.Find);
        Assert.Equal(2, plan.Targets.Count);
        string junction = Path.Join(bad.Output, "linked"), outsideFile = Path.Join(outside.Path, "keep.txt");
        File.WriteAllText(outsideFile, "outside contents");
        await OpportunityReviewValidatorTests.CreateJunctionAsync(junction, outside.Path);
        string? recycledPath = null;
        try
        {
            var result = await _operations.ExecuteCleanupAsync(plan, 0, new InlineProgress(_ => { }), default,
                (name, data) =>
                {
                    if (name == "cleanup-location-result" && data is CleanupLocationResult item && item.Location.Path == good.Output)
                        recycledPath = item.Recycle?.RecycledPath;
                }, discover: DeveloperOpportunityFixture.Find);
            Assert.Null(result.ValidationError); Assert.NotNull(result.Validation);
            Assert.Equal(1, result.RecycledCount); Assert.False(result.Cancelled);
            var skipped = Assert.Single(result.Locations, item => item.Outcome == CleanupOutcome.Skipped);
            Assert.Equal(bad.Output, skipped.Location.Path); Assert.False(skipped.Attempted);
            Assert.Contains("not followed", skipped.Message);
            Assert.Equal(good.Output, Assert.Single(result.Locations, item => item.Outcome == CleanupOutcome.Recycled).Location.Path);
            Assert.NotNull(recycledPath); Assert.False(Directory.Exists(good.Output));
            Assert.Equal(good.Content, File.ReadAllText(Path.Join(recycledPath, "result.dll")));
            Assert.Equal(bad.Content, File.ReadAllText(bad.File));
            Assert.Equal("outside contents", File.ReadAllText(outsideFile));
            Assert.Equal(good.SourceContent, File.ReadAllText(good.Source));
            Assert.Equal(bad.SourceContent, File.ReadAllText(bad.Source));
        }
        finally
        {
            Directory.Delete(junction);
            if (recycledPath is not null) DeletionTests.RestoreFixture(recycledPath, good.Output);
        }
        Assert.Equal(good.Content, File.ReadAllText(good.File));
    }

    [Fact]
    public async Task AReadyBuildThatBecomesUncertainAfterConfirmationIsSkippedWithoutRecycling()
    {
        using var fixture = new TestDirectory();
        var project = CreateProject(fixture.Path, "changed-rebuildability", 'r', 4096);
        var scan = await new VolumeScanner().ScanAsync(fixture.Path, preferFast: false);
        var plan = await _operations.PrepareCleanupAsync(scan, OpportunityDetector.Find(scan), discover: DeveloperOpportunityFixture.Find);
        var captured = Assert.Single(plan.Preview.Locations);
        Assert.Equal(CleanupReadiness.Ready, plan.BuildAssessments[captured.DirectoryIndex].State);
        IReadOnlyList<Opportunity> Discover(ScanSnapshot current, CancellationToken token) =>
            DeveloperOpportunityFixture.Find(current, token).Select(finding => finding with { IsRegeneratable = false }).ToArray();
        var updates = new List<CleanupProgress>();
        var result = await _operations.ExecuteCleanupAsync(plan, 0, new InlineProgress(updates.Add), default,
            (_, _) => { }, discover: Discover);
        var skipped = Assert.Single(result.Locations);
        Assert.Equal(CleanupOutcome.Skipped, skipped.Outcome);
        Assert.False(skipped.Attempted); Assert.Null(skipped.Recycle);
        Assert.Equal(0, result.RecycledCount);
        Assert.Same(skipped, Assert.Single(updates, update => update.Result is not null).Result);
        Assert.Equal(project.Content, File.ReadAllText(project.File));
        Assert.Equal(project.SourceContent, File.ReadAllText(project.Source));
        Assert.True(Directory.Exists(project.Output));
    }

    [Fact]
    public async Task RecentlyTouchedBuildsAreSkippedBothAfterConfirmationAndAfterTheInitialFreshCheck()
    {
        foreach (bool touchAfterFreshCheck in new[] { false, true })
        {
            using var fixture = new TestDirectory();
            var project = CreateProject(fixture.Path, "active-build", 'x', 4096);
            var scan = await new VolumeScanner().ScanAsync(fixture.Path, preferFast: false);
            var plan = await _operations.PrepareCleanupAsync(scan, OpportunityDetector.Find(scan), discover: DeveloperOpportunityFixture.Find);
            Assert.True(plan.CanExecute);
            if (!touchAfterFreshCheck) File.SetLastWriteTimeUtc(project.File, DateTime.UtcNow);
            int discoveryCalls = 0;
            IReadOnlyList<Opportunity> Discover(ScanSnapshot current, CancellationToken token)
            {
                var found = DeveloperOpportunityFixture.Find(current, token);
                if (touchAfterFreshCheck && ++discoveryCalls == 1)
                    File.SetLastWriteTimeUtc(project.File, DateTime.UtcNow);
                return found;
            }
            var result = await _operations.ExecuteCleanupAsync(plan, 0, new InlineProgress(_ => { }), default,
                (_, _) => { }, discover: Discover);
            var skipped = Assert.Single(result.Locations);
            Assert.Equal(CleanupOutcome.Skipped, skipped.Outcome);
            Assert.False(skipped.Attempted); Assert.Null(skipped.Recycle);
            Assert.Equal(0, result.RecycledCount);
            Assert.Equal(project.Content, File.ReadAllText(project.File));
            Assert.Equal(project.SourceContent, File.ReadAllText(project.Source));
        }
    }

    [Fact]
    public async Task ChangedRulesAndReplacedNativeFoldersAreSkippedBeforeRecycling()
    {
        using var fixture = new TestDirectory();
        var changedRule = CreateProject(fixture.Path, "changed-rule", 'a', 4096);
        var replaced = CreateProject(fixture.Path, "replaced", 'b', 8192);
        var scan = await new VolumeScanner().ScanAsync(fixture.Path, preferFast: false);
        var plan = await _operations.PrepareCleanupAsync(scan, OpportunityDetector.Find(scan), discover: DeveloperOpportunityFixture.Find);
        Assert.True(plan.CanExecute); Assert.Equal(2, plan.Targets.Count);
        File.Delete(changedRule.Marker);
        string original = replaced.Output + "-original"; Directory.Move(replaced.Output, original);
        Directory.CreateDirectory(replaced.Output);
        string replacementFile = Path.Join(replaced.Output, "new.dll"); File.WriteAllText(replacementFile, "replacement contents");

        var result = await _operations.ExecuteCleanupAsync(plan, 0, new InlineProgress(_ => { }), default, (_, _) => { }, discover: DeveloperOpportunityFixture.Find);

        Assert.Equal(0, result.RecycledCount); Assert.False(result.Cancelled); Assert.Null(result.ValidationError);
        Assert.Equal(2, result.Locations.Count);
        Assert.All(result.Locations, item =>
        { Assert.Equal(CleanupOutcome.Skipped, item.Outcome); Assert.False(item.Attempted); Assert.Null(item.Recycle); });
        Assert.NotNull(result.Validation); Assert.Empty(result.Validation.ValidatedLocations);
        Assert.Equal(changedRule.Content, File.ReadAllText(changedRule.File));
        Assert.Equal(replaced.Content, File.ReadAllText(Path.Join(original, "result.dll")));
        Assert.Equal("replacement contents", File.ReadAllText(replacementFile));
        Assert.Equal(changedRule.SourceContent, File.ReadAllText(changedRule.Source));
        Assert.Equal(replaced.SourceContent, File.ReadAllText(replaced.Source));
    }

    [Fact]
    public async Task LogicalPlansRetainTheirPreconfirmationIdentityWhenAReplacementStillMatchesTheRule()
    {
        using var fixture = new TestDirectory(); var project = CreateProject(fixture.Path, "logical", 'c', 4096);
        var native = await new VolumeScanner().ScanAsync(fixture.Path, preferFast: false);
        var logical = AsLogical(native);
        var plan = await _operations.PrepareCleanupAsync(logical, OpportunityDetector.Find(logical), discover: DeveloperOpportunityFixture.Find);
        Assert.True(plan.CanExecute); Assert.False(Assert.Single(plan.Targets).HasAllocationData);
        string original = project.Output + "-original"; Directory.Move(project.Output, original);
        Directory.CreateDirectory(project.Output);
        string replacementFile = Path.Join(project.Output, "replacement.dll"); File.WriteAllText(replacementFile, "new identity");

        var result = await _operations.ExecuteCleanupAsync(plan, 0, new InlineProgress(_ => { }), default, (_, _) => { }, discover: DeveloperOpportunityFixture.Find);

        Assert.NotNull(result.Validation);
        Assert.Equal(project.Output, Assert.Single(result.Validation.ValidatedLocations).Path);
        var skipped = Assert.Single(result.Locations); Assert.Equal(CleanupOutcome.Skipped, skipped.Outcome);
        Assert.False(skipped.Attempted); Assert.Null(skipped.Recycle);
        Assert.Contains("replaced since confirmation", skipped.Message, StringComparison.Ordinal);
        Assert.Equal(0, result.RecycledCount); Assert.False(result.Cancelled);
        Assert.Equal(project.Content, File.ReadAllText(Path.Join(original, "result.dll")));
        Assert.Equal("new identity", File.ReadAllText(replacementFile));
        Assert.Equal(project.SourceContent, File.ReadAllText(project.Source));
    }

    [Fact]
    public async Task WindowsBatchCancellationAfterFirstSuccessLeavesRemainingFoldersAndProjectSourceIntact()
    {
        using var fixture = new TestDirectory();
        var first = CreateProject(fixture.Path, "first", 'd', 8192);
        var second = CreateProject(fixture.Path, "second", 'e', 4096);
        var projects = new[] { first, second };
        var scan = await new VolumeScanner().ScanAsync(fixture.Path, preferFast: false);
        var plan = await _operations.PrepareCleanupAsync(scan, OpportunityDetector.Find(scan), discover: DeveloperOpportunityFixture.Find);
        Assert.Equal(2, plan.Targets.Count); Assert.Empty(plan.BlockedLocations);
        using var cancellation = new CancellationTokenSource();
        var recycledDestinations = new List<(string Recycled, string Original)>();
        var progress = new InlineProgress(update =>
        { if (update.Completed == 1 && recycledDestinations.Count == 1) cancellation.Cancel(); });
        try
        {
            var result = await _operations.ExecuteCleanupAsync(plan, 0, progress, cancellation.Token, (name, data) =>
            {
                if (name == "cleanup-location-result" && data is CleanupLocationResult item && item.Recycle?.RecycledPath is { } destination)
                    recycledDestinations.Add((destination, item.Location.Path));
            }, discover: DeveloperOpportunityFixture.Find);
            Assert.True(cancellation.IsCancellationRequested); Assert.True(result.Cancelled);
            Assert.Equal(1, result.RecycledCount); Assert.Null(result.ValidationError);
            var moved = Assert.Single(result.Locations, item => item.Outcome == CleanupOutcome.Recycled);
            var remaining = Assert.Single(result.Locations, item => item.Outcome == CleanupOutcome.NotProcessed);
            Assert.True(moved.Attempted); Assert.False(remaining.Attempted); Assert.Null(remaining.Recycle);
            string destination = Assert.IsType<string>(moved.Recycle?.RecycledPath);
            Assert.Equal(destination, Assert.Single(recycledDestinations).Recycled);
            Assert.False(Directory.Exists(moved.Location.Path)); Assert.True(Directory.Exists(remaining.Location.Path));
            var movedProject = Assert.Single(projects, project => project.Output == moved.Location.Path);
            Assert.Equal(movedProject.Content, File.ReadAllText(Path.Join(destination, "result.dll")));
            var remainingProject = Assert.Single(projects, project => project.Output == remaining.Location.Path);
            Assert.Equal(remainingProject.Content, File.ReadAllText(remainingProject.File));
            foreach (var project in projects)
            {
                Assert.Equal(project.SourceContent, File.ReadAllText(project.Source));
                Assert.Equal("<Project />", File.ReadAllText(project.Marker));
            }
        }
        finally
        {
            // Restore only destinations returned for this unique owned fixture.
            // The existing helper verifies its exact $I record before removal.
            foreach (var item in recycledDestinations) DeletionTests.RestoreFixture(item.Recycled, item.Original);
        }
        foreach (var project in projects) Assert.Equal(project.Content, File.ReadAllText(project.File));
    }

    private static ProjectFixture CreateProject(string root, string name, char content, int bytes)
    {
        string project = Directory.CreateDirectory(Path.Join(root, name)).FullName;
        string marker = Path.Join(project, "app.csproj"); File.WriteAllText(marker, "<Project />");
        string source = Path.Join(project, "Program.cs"), sourceContent = "// Authored source " + Guid.NewGuid().ToString("N");
        File.WriteAllText(source, sourceContent);
        string output = Directory.CreateDirectory(Path.Join(project, "bin")).FullName;
        string file = Path.Join(output, "result.dll"), contents = new(content, bytes); File.WriteAllText(file, contents);
        BuildActivityFixture.AgeProject(project);
        return new(marker, source, sourceContent, output, file, contents);
    }
    private static ScanSnapshot AsLogical(ScanSnapshot scan) => new(scan.RootPath, "Basic folder scan", scan.Records,
        scan.Links, scan.NameArena, scan.RootIndex, scan.FirstLinks, scan.ChildHeads, scan.NextLinks, scan.DirectoryLogical,
        scan.DirectoryAllocated, false, false, false, scan.Warnings, scan.Metrics, scan.EntryFlags,
        scan.WarningCount, scan.DirectoryCount, scan.FallbackReason);
    private sealed record ProjectFixture(string Marker, string Source, string SourceContent, string Output, string File, string Content);
    private sealed class InlineProgress(Action<CleanupProgress> callback) : IProgress<CleanupProgress>
    { public void Report(CleanupProgress value) => callback(value); }
}
