using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using SpaceMaid.Core.Analysis;
using SpaceMaid.Core.Scanning;

namespace SpaceMaid.App;

internal enum CleanupOutcome { Recycled, Skipped, Failed, Cancelled, NotProcessed, PermanentlyDeleted, Partial, Uncertain }
internal sealed record CleanupLocationResult(Opportunity Location, CleanupOutcome Outcome,
    string Message, bool Attempted = false, RecycleResult? Recycle = null);
internal sealed record CleanupProgress(int Completed, int Total, string Path, string Message,
    CleanupLocationResult? Result = null);
internal sealed record CleanupExecutionJournal(Action<Opportunity> Starting, Action<CleanupLocationResult> Completed,
    Func<bool> ShouldStop)
{
    public Action<Opportunity>? ValidateTarget { get; init; }
}
internal sealed record CleanupBatchResult(IReadOnlyList<CleanupLocationResult> Locations,
    OpportunityReviewValidation? Validation, string? ValidationError = null, string? RefreshNote = null)
{
    // Only the pre-execution validation catch can establish this proof. A
    // missing Validation alone says nothing about whether mutation began.
    public bool ValidationFailedBeforeExecution { get; init; }
    public bool CanReviewAgain => ValidationFailedBeforeExecution && Validation is null && ValidationError is not null
        && Locations.All(item => !item.Attempted && item.Outcome is CleanupOutcome.Skipped or CleanupOutcome.NotProcessed);
    public ScanSnapshot? RefreshedSnapshot { get; init; }
    public IReadOnlyList<Opportunity>? RefreshedFindings { get; init; }
    public int RecycledCount => Locations.Count(item => item.Outcome == CleanupOutcome.Recycled);
    public int DeletedCount => Locations.Count(item => item.Outcome == CleanupOutcome.PermanentlyDeleted);
    public bool Cancelled => Locations.Any(item => item.Outcome is CleanupOutcome.Cancelled or CleanupOutcome.NotProcessed);
    public string Summary => CanReviewAgain ? (Cancelled ? "Validation cancelled. No cleanup started." : "Validation could not finish. No cleanup started.")
        : $"{RecycledCount:N0} recycled · {DeletedCount:N0} permanently deleted · {Locations.Count(item => item.Outcome == CleanupOutcome.Skipped):N0} skipped"
        + $" · {Locations.Count(item => item.Outcome == CleanupOutcome.Failed):N0} failed"
        + (Locations.Any(item => item.Outcome is CleanupOutcome.Partial or CleanupOutcome.Uncertain)
            ? $" · {Locations.Count(item => item.Outcome is CleanupOutcome.Partial or CleanupOutcome.Uncertain):N0} need checking" : "")
        + (Cancelled ? " · Cancelled; some contents may already have been removed." : ".")
        + (RecycledCount > 0 ? " Space stays occupied until the Recycle Bin is emptied." : "");
}

// Confirmation authorizes only these captured directory identities. Fresh
// classification and the recycler's live identity checks do not widen consent.
internal static class CleanupBatch
{
    internal static Task<CleanupBatchResult> ExecuteAsync(CleanupPlan plan, nint owner,
        IProgress<CleanupProgress> progress, CancellationToken token, Action<string, object> diagnostic,
        IReadOnlyDictionary<string, WorktreeCleanupPolicy>? checkedWorktrees = null, OpportunityDiscovery? discover = null,
        FileOperations? operations = null)
        => ExecuteCoreAsync(plan, owner, progress, token, diagnostic, checkedWorktrees, discover, operations, null, null, null, null);

    internal static Task<CleanupBatchResult> ExecuteJournaledAsync(CleanupPlan plan, nint owner,
        IProgress<CleanupProgress> progress, CancellationToken token, Action<string, object> diagnostic,
        IReadOnlyDictionary<string, WorktreeCleanupPolicy>? checkedWorktrees, OpportunityDiscovery discover,
        FileOperations operations, CleanupExecutionJournal journal)
        => ExecuteCoreAsync(plan, owner, progress, token, diagnostic, checkedWorktrees, discover, operations, journal, null, null, null);

    internal static Task<CleanupBatchResult> ExecuteInteractiveJournaledAsync(CleanupPlan plan, nint owner,
        IProgress<CleanupProgress> progress, CancellationToken token, Action<string, object> diagnostic,
        IReadOnlyDictionary<string, WorktreeCleanupPolicy> checkedWorktrees, OpportunityDiscovery discover,
        FileOperations operations, CleanupExecutionJournal journal,
        Func<FolderDeletionTarget, CancellationToken, Task<bool>> confirmAdministratorRetry)
        => ExecuteInteractiveRecoveryAsync(plan, owner, progress, token, diagnostic, checkedWorktrees, discover, operations, journal, confirmAdministratorRetry, null);

    internal static Task<CleanupBatchResult> ExecuteInteractiveRecoveryAsync(CleanupPlan plan, nint owner,
        IProgress<CleanupProgress> progress, CancellationToken token, Action<string, object> diagnostic,
        IReadOnlyDictionary<string, WorktreeCleanupPolicy> checkedWorktrees, OpportunityDiscovery discover,
        FileOperations operations, CleanupExecutionJournal journal,
        Func<FolderDeletionTarget, CancellationToken, Task<bool>> confirmAdministratorRetry,
        Func<FolderDeletionTarget, CancellationToken, Task<bool>>? resolveLocks)
        => ExecuteCoreAsync(plan, owner, progress, token, diagnostic, checkedWorktrees, discover, operations, journal, confirmAdministratorRetry, resolveLocks, null);

    internal static Task<CleanupBatchResult> ExecuteInteractivePermissionRecoveryAsync(CleanupPlan plan, nint owner,
        IProgress<CleanupProgress> progress, CancellationToken token, Action<string, object> diagnostic,
        IReadOnlyDictionary<string, WorktreeCleanupPolicy> checkedWorktrees, OpportunityDiscovery discover,
        FileOperations operations, CleanupExecutionJournal journal,
        Func<FolderDeletionTarget, CancellationToken, Task<bool>> confirmAdministratorRetry,
        Func<FolderDeletionTarget, CancellationToken, Task<bool>>? resolveLocks,
        Func<FolderDeletionTarget, SpaceMaid.Core.IO.RecyclePermissionTarget, CancellationToken, Task<bool>>? confirmRepair)
        => ExecuteCoreAsync(plan, owner, progress, token, diagnostic, checkedWorktrees, discover, operations, journal, confirmAdministratorRetry, resolveLocks, confirmRepair);

    private static async Task<CleanupBatchResult> ExecuteCoreAsync(CleanupPlan plan, nint owner,
        IProgress<CleanupProgress> progress, CancellationToken token, Action<string, object> diagnostic,
        IReadOnlyDictionary<string, WorktreeCleanupPolicy>? checkedWorktrees, OpportunityDiscovery? discover,
        FileOperations? operations, CleanupExecutionJournal? journal,
        Func<FolderDeletionTarget, CancellationToken, Task<bool>>? confirmAdministratorRetry,
        Func<FolderDeletionTarget, CancellationToken, Task<bool>>? resolveLocks,
        Func<FolderDeletionTarget, SpaceMaid.Core.IO.RecyclePermissionTarget, CancellationToken, Task<bool>>? confirmRepair)
    {
        ArgumentNullException.ThrowIfNull(discover);
        operations ??= new();
        var results = plan.BlockedLocations.Select(item => new CleanupLocationResult(item.Opportunity,
            CleanupOutcome.Skipped, item.Reason)).ToList();
        OpportunityReviewValidation? validation;
        Dictionary<(string ProviderId, string Path, string RuleId), Opportunity> current;
        Dictionary<(string ProviderId, string Path, string RuleId), string> exclusions;
        IReadOnlyDictionary<int, BuildCleanupAssessment> currentAssessments;
        var buildsByTarget = new Dictionary<string, List<Opportunity>>(StringComparer.Ordinal);
        var knownBuildBlocks = new Dictionary<string, string>(StringComparer.Ordinal);
        const string UnverifiedBuild = "A previously detected build could not be verified under its original rule · Kept";
        bool IsUnverifiedBuild(Opportunity known, Opportunity? match, ScanSnapshot snapshot,
            IReadOnlyDictionary<int, BuildCleanupAssessment> assessments)
            => !(match is { IsBuildOutput: true, IsRegeneratable: true }
                 && assessments[match.DirectoryIndex].State == CleanupReadiness.Ready)
               && snapshot.FindEntry(known.Path) is not null;
        try
        {
            progress.Report(new(0, plan.Targets.Count, "", "Checking confirmed folders again…"));
            validation = await operations.ReviewCleanupAsync(plan.Snapshot, plan.Preview.Locations, token, diagnostic, discover,
                new InlineValidationProgress(update => progress.Report(new(update.Completed, update.Total, "", "Checking confirmed folders…"))));
            current = validation.ValidatedLocations.ToDictionary(location => (location.ProviderId, location.Path, location.RuleId));
            exclusions = validation.ExcludedLocations.DistinctBy(item => (item.Opportunity.ProviderId, item.Opportunity.Path, item.Opportunity.RuleId))
                .ToDictionary(item => (item.Opportunity.ProviderId, item.Opportunity.Path, item.Opportunity.RuleId), item => item.Reason);
            currentAssessments = await operations.AssessBuildCleanupAsync(validation.Snapshot, validation.Findings, plan.BuildPolicy, token);
            var selectedDirectories = validation.ValidatedLocations.DistinctBy(location => location.DirectoryIndex)
                .ToDictionary(location => location.DirectoryIndex, location => location.Path);
            if (plan.RequiresVerifiedBuilds)
            {
                var selectedPaths = validation.ValidatedLocations.Select(item => item.Path).ToHashSet(StringComparer.Ordinal);
                var matches = validation.Findings.ToLookup(item => (item.ProviderId, item.RuleId, item.Title, item.Category, item.Path));
                foreach (var known in plan.CapturedBuilds)
                {
                    token.ThrowIfCancellationRequested();
                    var covered = new List<string>();
                    for (string? path = known.Path; path is not null; path = Path.GetDirectoryName(path))
                        if (selectedPaths.Contains(path)) covered.Add(path);
                    if (covered.Count == 0) continue;
                    var match = matches[(known.ProviderId, known.RuleId, known.Title, known.Category, known.Path)].FirstOrDefault();
                    if (!IsUnverifiedBuild(known, match, validation.Snapshot, currentAssessments)) continue;
                    foreach (string path in covered) knownBuildBlocks[path] = UnverifiedBuild;
                }
            }
            IOpportunityInventory inventory = validation.Snapshot;
            foreach (var build in validation.Findings.Where(location => location.IsBuildOutput || location.CleanupBlockReason.Length > 0))
            {
                int directory = build.DirectoryIndex, remaining = inventory.FileCount;
                while (directory >= 0 && remaining-- > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (selectedDirectories.TryGetValue(directory, out string? path))
                    {
                        if (!buildsByTarget.TryGetValue(path, out var builds)) buildsByTarget.Add(path, builds = []);
                        if (!builds.Any(item => item.DirectoryIndex == build.DirectoryIndex)) builds.Add(build);
                    }
                    int link = inventory.PrimaryLink(directory);
                    if (link < 0) break;
                    directory = inventory.LinkParent(link);
                }
            }
        }
        catch (Exception error) when (IsExpected(error))
        {
            var outcome = error is OperationCanceledException ? CleanupOutcome.NotProcessed : CleanupOutcome.Skipped;
            results.AddRange(plan.Preview.Locations.Select(location => new CleanupLocationResult(location, outcome,
                "No cleanup started: " + error.Message)));
            diagnostic("cleanup-validation-failed", new { Error = error.ToString() });
            return new(results.AsReadOnly(), null, error.Message) { ValidationFailedBeforeExecution = true };
        }
        int completed = 0;
        bool journalFailed = false;
        void RecordStarting(Opportunity location)
        {
            try { journal?.Starting(location); }
            catch (Exception error) when (IsExpected(error)) { journalFailed = error is not OperationCanceledException; throw; }
        }
        foreach (var target in plan.Targets)
        {
            var location = plan.Preview.Locations[completed];
            CleanupLocationResult result;
            bool cancelRest = false;
            if (token.IsCancellationRequested || journalFailed || journal?.ShouldStop() == true)
                result = new(location, CleanupOutcome.NotProcessed, "Not started because cleanup was cancelled.");
            else if (!current.ContainsKey((location.ProviderId, location.Path, location.RuleId)))
                result = new(location, CleanupOutcome.Skipped, exclusions.GetValueOrDefault((location.ProviderId, location.Path, location.RuleId))
                    ?? "Folder is missing, replaced or no longer matches its original detection rule.");
            else
            {
                bool attempted = false;
                try
                {
                    // Retain the pre-confirmation native identity even for a
                    // logical-only scan; never capture a replacement's identity.
                    if (knownBuildBlocks.TryGetValue(target.Path, out string? knownBlock)) throw new InvalidOperationException(knownBlock);
                    await Task.Run(target.ValidateCurrent, token);
                    var freshLocation = current[(location.ProviderId, location.Path, location.RuleId)];
                    var freshAssessment = currentAssessments[freshLocation.DirectoryIndex];
                    bool permanent = plan.BuildAction == BuildCleanupAction.PermanentlyDelete && location.IsBuildOutput;
                    if (permanent && (!location.IsRegeneratable || !freshLocation.IsBuildOutput || !freshLocation.IsRegeneratable
                        || freshAssessment.State != CleanupReadiness.Ready
                        || plan.BuildAssessments[location.DirectoryIndex].State != CleanupReadiness.Ready))
                        throw new InvalidOperationException("Permanent deletion requires verified rebuildable build output with no recent activity.");
                    if (freshAssessment.State == CleanupReadiness.Protected
                        || freshAssessment.State == CleanupReadiness.NeedsReview
                        && plan.BuildAssessments[location.DirectoryIndex].State == CleanupReadiness.Ready)
                        throw new InvalidOperationException(freshAssessment.Reason);
                    async Task CheckActivityAsync(ScanSnapshot snapshot, Opportunity checkedLocation, IReadOnlyList<Opportunity> nestedBuilds,
                        IReadOnlyDictionary<int, BuildCleanupAssessment> assessments)
                    {
                        if (checkedWorktrees?.Keys.Any(path => GitWorktreeGuard.Covers(target.Path, path)) == true)
                            progress.Report(new(completed, plan.Targets.Count, target.Path, "Checking worktree Git state again…"));
                        var gitBlocks = await operations.CheckWorktreesAsync(snapshot, [checkedLocation],
                            checkedWorktrees ?? new Dictionary<string, WorktreeCleanupPolicy>(), token, diagnostic);
                        if (gitBlocks.TryGetValue(location.Path, out string? reason)) throw new InvalidOperationException(reason);
                        if (nestedBuilds.Count > 0)
                        {
                            progress.Report(new(completed, plan.Targets.Count, target.Path, "Checking build activity…"));
                            foreach (var build in nestedBuilds)
                            {
                                var assessment = assessments[build.DirectoryIndex];
                                if (assessment.State == CleanupReadiness.Protected) throw new InvalidOperationException(assessment.Reason);
                                if (plan.RequiresVerifiedBuilds && build.IsBuildOutput
                                    && (!build.IsRegeneratable || assessment.State != CleanupReadiness.Ready))
                                    throw new InvalidOperationException("Contains build output whose rebuildability could not be verified · Kept");
                                if (!build.IsBuildOutput) continue;
                                var live = await operations.CheckBuildActivityAsync(build, plan.BuildPolicy, token, snapshot);
                                if (live.State == CleanupReadiness.Protected
                                    || live.State == CleanupReadiness.NeedsReview && assessment.State == CleanupReadiness.Ready)
                                    throw new InvalidOperationException(live.Reason);
                            }
                        }
                    }
                    await CheckActivityAsync(validation.Snapshot, location, buildsByTarget.GetValueOrDefault(location.Path) ?? [], currentAssessments);

                    async Task RecheckRetryAsync()
                    {
                        var retry = await operations.ReviewCleanupAsync(validation.Snapshot, [freshLocation], token, diagnostic, discover);
                        if (retry.ValidatedLocations.Count != 1)
                            throw new InvalidOperationException("The folder no longer meets the original cleanup rules. Review it again.");
                        var assessments = await operations.AssessBuildCleanupAsync(retry.Snapshot, retry.Findings, plan.BuildPolicy, token);
                        var retryAssessment = assessments[retry.ValidatedLocations[0].DirectoryIndex];
                        if (retryAssessment.State == CleanupReadiness.Protected ||
                            retryAssessment.State == CleanupReadiness.NeedsReview && freshAssessment.State == CleanupReadiness.Ready)
                            throw new InvalidOperationException(retryAssessment.Reason);
                        var currentBuilds = retry.Findings.Where(item =>
                            GitWorktreeGuard.Covers(target.Path, item.Path) && (item.IsBuildOutput || item.CleanupBlockReason.Length > 0)).ToArray();
                        if (plan.RequiresVerifiedBuilds)
                        {
                            var matches = currentBuilds.ToLookup(item => (item.ProviderId, item.RuleId, item.Title, item.Category, item.Path));
                            foreach (var known in plan.CapturedBuilds.Where(item => GitWorktreeGuard.Covers(target.Path, item.Path)))
                            {
                                token.ThrowIfCancellationRequested();
                                var match = matches[(known.ProviderId, known.RuleId, known.Title, known.Category, known.Path)].FirstOrDefault();
                                if (IsUnverifiedBuild(known, match, retry.Snapshot, assessments)) throw new InvalidOperationException(UnverifiedBuild);
                            }
                        }
                        await CheckActivityAsync(retry.Snapshot, retry.ValidatedLocations[0], currentBuilds, assessments);
                    }
                    await Task.Run(target.ValidateCurrent, token);
                    token.ThrowIfCancellationRequested();
                    if (permanent)
                    {
                        progress.Report(new(completed, plan.Targets.Count, target.Path, "Checking permanent deletion…"));
                        var fresh = await operations.Files.MeasureFolderAsync(target.Path, token, diagnostic, validation.Snapshot);
                        if (!fresh.HasAllocationData || fresh.WarningCount > 0 || fresh.RootEntry.IsIncomplete)
                            throw new IOException("Build contents could not be fully verified for permanent deletion · Kept");
                        var build = freshLocation with { DirectoryIndex = fresh.RootIndex };
                        var assessment = BuildCleanupProtection.Assess(fresh, [build], plan.BuildPolicy, token)[fresh.RootIndex];
                        if (assessment.State != CleanupReadiness.Ready)
                            throw new InvalidOperationException(assessment.Reason);
                        var live = await operations.CheckBuildActivityAsync(freshLocation, plan.BuildPolicy, token, fresh);
                        if (live.State != CleanupReadiness.Ready) throw new InvalidOperationException(live.Reason);
                        progress.Report(new(completed, plan.Targets.Count, target.Path, "Permanently deleting verified build output…"));
                        journal?.ValidateTarget?.Invoke(location);
                        RecordStarting(location);
                        await Task.Run(() => target.DeletePermanently(operations.Files, fresh, token, () => attempted = true), token);
                        result = new(location, CleanupOutcome.PermanentlyDeleted, "Permanently deleted verified rebuildable build output.", true);
                    }
                    else
                    {
                        progress.Report(new(completed, plan.Targets.Count, target.Path, "Moving to Recycle Bin…"));
                        journal?.ValidateTarget?.Invoke(location);
                        RecordStarting(location);
                        attempted = true;
                        var recycled = await operations.RecycleWithRepairRecoveryAsync(target, owner, token, diagnostic,
                            confirmAdministratorRetry, RecheckRetryAsync, () =>
                            {
                                if (journal?.ShouldStop() == true) throw new OperationCanceledException(token);
                                journal?.ValidateTarget?.Invoke(location);
                            }, resolveLocks, confirmRepair);
                        cancelRest = recycled.Cancelled;
                        result = new(location, recycled.Cancelled ? CleanupOutcome.Cancelled : CleanupOutcome.Recycled,
                            recycled.Cancelled ? "Cancelled; some contents may already have moved." : "Moved to Recycle Bin.", true, recycled);
                        if (recycled.Cancelled && journal is not null) result = result with { Outcome = CleanupOutcome.Uncertain };
                    }
                }
                catch (Exception error) when (IsExpected(error))
                {
                    result = new(location, attempted && journal is not null ? CleanupOutcome.Uncertain
                        : error is OperationCanceledException ? CleanupOutcome.Cancelled : attempted ? CleanupOutcome.Failed : CleanupOutcome.Skipped,
                        error.Message + (attempted ? " Some contents may already have moved." : ""), attempted);
                }
            }
            results.Add(result); completed++;
            if (journal is not null && !journalFailed)
            {
                try { journal.Completed(result); }
                catch (Exception error) when (IsExpected(error))
                {
                    // A durable starting record remains uncertain if this write
                    // fails. Never admit another mutation after losing the log.
                    journalFailed = true;
                    diagnostic("cleanup-journal-failed", new { Error = error.ToString() });
                }
            }
            diagnostic("cleanup-location-result", result);
            progress.Report(new(completed, plan.Targets.Count, target.Path, result.Message, result));
            if (cancelRest)
            {
                results.AddRange(plan.Preview.Locations.Skip(completed).Select(remaining => new CleanupLocationResult(remaining,
                    CleanupOutcome.NotProcessed, "Not started because cleanup was cancelled.")));
                break;
            }
        }
        return new(results.AsReadOnly(), validation, journalFailed ? "Cleanup stopped because its result journal could not be saved." : null);
    }

    internal static bool IsExpected(Exception error) => error is IOException or InvalidDataException or OverflowException or Win32Exception
        or UnauthorizedAccessException or InvalidOperationException or ArgumentException or OperationCanceledException
        or COMException or DllNotFoundException or EntryPointNotFoundException or NotSupportedException;
    private sealed class InlineValidationProgress(Action<OpportunityValidationProgress> report) : IProgress<OpportunityValidationProgress>
    { public void Report(OpportunityValidationProgress value) => report(value); }
}
