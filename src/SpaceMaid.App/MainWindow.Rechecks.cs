using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using SpaceMaid.Core.Analysis;
using SpaceMaid.Core.Scanning;

namespace SpaceMaid.App;

public partial class MainWindow
{
    private string? _explorerRecheckPath;
    private bool _explorerReturnPending;
    private readonly HashSet<ScanRecheckRequest> _staleScopes = [];

    private ScanLog StartActionLog(string action, string path)
    {
        var log = new ScanLog(LogDirectory);
        ShowActionLog(log);
        log.Record("file-action-start", new { Action = action, Path = path });
        return log;
    }

    private void ShowActionLog(ScanLog log)
    {
        _scanLogPath = log.FilePath;
        OpenLogButton.ToolTip = log.FilePath;
        OpenLogButton.Visibility = log.FilePath is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal async Task RecheckFolderAsync(string path)
    {
        if (_snapshot is not { } scan || !CanOpenEntryMenu(scan)) return;
        if (RequiresInventoryRescan(scan))
        {
            StatusText.Text = !scan.HasAllocationData
                ? "This inventory has logical sizes only. Choose Rescan inventory to refresh it; folder-only recheck is unavailable."
                : "Choose Rescan inventory to refresh this inventory; another folder-only recheck cannot resolve it.";
            OfferFullInventoryRescan(scan);
            return;
        }
        using var work = new CancellationTokenSource();
        using var log = StartActionLog("recheck", path);
        _work = work; SetBusy(true);
        try { await RefreshAffectedAsync(scan, [new(NearestAvailableFolder(scan, path))], "Folder rechecked.", work.Token, log); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException or Win32Exception
            or UnauthorizedAccessException or InvalidOperationException or ArgumentException or OperationCanceledException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            log.Record("recheck-failed", new { Error = ex.ToString() });
            ShowRecheckFailure(scan, path, ex);
        }
        finally { _work = null; if (!_closing) { ShowActionLogError(log); SetBusy(false); } }
    }

    internal void ShowRecheckFailure(ScanSnapshot scan, string path, Exception error)
    {
        if (_closing || !ReferenceEquals(_snapshot, scan)) return;
        bool fullRescan = ScanRechecker.RequiresFullRescan(error);
        string message = error is OperationCanceledException ? "Recheck cancelled. Results remain out of date."
            : $"Recheck could not finish: {error.Message}";
        if (fullRescan) message += " Choose Rescan inventory; previous results remain available.";
        MarkScanStale(message, [new(fullRescan ? scan.RootPath : path)]);
        if (fullRescan) OfferFullInventoryRescan(scan);
    }

    private string NearestAvailableFolder(ScanSnapshot scan, string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            if (scan.FindEntry(current) is { } link && scan.Entry(link).IsDirectory && Operations.Files.DirectoryExists(current)) return current;
        throw new IOException("The scanned location is no longer available. Scan its drive again.");
    }

    private async Task<bool> RefreshAffectedAsync(ScanSnapshot scan, IReadOnlyList<ScanRecheckRequest> requests,
        string note, CancellationToken token, ScanLog log, ScanSnapshot? prechecked = null,
        IReadOnlyList<Opportunity>? findings = null, bool background = false)
    {
        if (!background)
        {
            StatusText.Text = prechecked is null ? "Updating affected folders…" : "Updating checked results…";
            _staleScopes.UnionWith(requests);
        }
        var timer = Stopwatch.StartNew();
        var updated = prechecked ?? (background
            ? await Task.Run(() => Operations.RecheckAsync(scan, requests, token, log.Record), token)
            : await Operations.RecheckAsync(scan, requests, token, log.Record));
        token.ThrowIfCancellationRequested();
        if (_closing || !ReferenceEquals(_snapshot, scan)) return false;
        var analysis = await Task.Run(() =>
        {
            var classified = OpportunityExtensions.Analyze(updated, token);
            var opportunities = findings ?? classified.Findings;
            return (Opportunities: opportunities, Kinds: OpportunityKinds(opportunities),
                Total: Operations.EstimateCleanup(updated, opportunities, token), Groups: classified.Groups);
        }, token);
        log.Record("opportunity-extensions", new { Status = OpportunityExtensions.Status(updated), ExtensionLog = _extensions?.LogPath });
        PreparedExplorer explorer;
        ScanSortColumn column;
        bool descending, grouped;
        while (true)
        {
            if (background) await WaitForRecycleRefreshAsync(token, publishing: true);
            if (_browseIdle is { } idle) await idle.Task.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (_closing || !ReferenceEquals(_snapshot, scan)) return false;
            int revision = _explorerRevision, selectedLink = _selectedLink;
            string[] expanded = _explorer?.ExpandedPaths() ?? [];
            string selected = scan.EntryPath(selectedLink) ?? scan.RootPath;
            grouped = _selectionIsGroup;
            column = _treeSortColumn; descending = _treeDescending;
            // A background refresh may overlap navigation. Only the presentation
            // needs rebuilding if the user changes the view while it is prepared.
            explorer = await PrepareExplorerRefreshAsync(updated, analysis.Kinds,
                expanded, selected, SelectedTreePaths(), column, descending, _preferLogicalSize,
                token, _currentPath, RetainRemovedRows(updated, requests));
            token.ThrowIfCancellationRequested();
            if (_closing || !ReferenceEquals(_snapshot, scan)) return false;
            if (!_browsing && (!background || !RecycleRefreshBlocked(publishing: true)) && revision == _explorerRevision
                && selectedLink == _selectedLink && grouped == _selectionIsGroup) break;
        }
        var selectedOpportunities = _rows.Where(row => row.Selected).Select(row => row.SelectionIdentity).ToHashSet();
        string? detailPath = OpportunityBrowser?.Detail?.Path;
        var viewport = CaptureTreeViewport(includeVisibleNeighbors: true);
        var focus = CaptureExplorerFocus();
        PublishExplorerRefresh(explorer, column, descending, grouped);
        PublishOpportunities(updated, analysis.Opportunities, analysis.Groups, selectedOpportunities, detailPath, preserveScope: true);
        OpportunitiesTab.Content = "Cleanup";
        CandidateText.Text = SizeText.Format(analysis.Total.EstimatedBytes);
        CandidateCaption.Text = $"Observed · {_rows.Count:N0} {(_rows.Count == 1 ? "folder" : "folders")}";
        ScannedSizeLabel.Text = "Scanned";
        TreeNote.Text = $"Partial refresh · {updated.LastRecheckUtc!.Value.ToLocalTime():HH:mm:ss}";
        RefreshPathDriveSpace();
        _staleScopes.RemoveWhere(scope => requests.Any(request =>
            scope.Path.Equals(request.Path, StringComparison.Ordinal) && (!scope.Recursive || request.Recursive)
            || request.Recursive && scope.Path.StartsWith(request.Path.EndsWith(Path.DirectorySeparatorChar)
                ? request.Path : request.Path + Path.DirectorySeparatorChar, StringComparison.Ordinal)));
        _staleScopes.UnionWith(updated.IncompleteRecheckScopes);
        _scanStale = _staleScopes.Count > 0;
        UpdateExplorerSizeLabels();
        _scanStatus = note + $" Updated {updated.RecheckedPaths.Count:N0} locations in {timer.Elapsed.TotalSeconds:0.00}s; other folders retain earlier scan data.";
        string extensionStatus = OpportunityExtensions.Status(updated);
        if (extensionStatus.Length > 0) _scanStatus += " " + extensionStatus;
        StatusText.Text = _scanStatus;
        log.Record("recheck-published", new { ElapsedMs = timer.Elapsed.TotalMilliseconds, updated.RecheckedPaths,
            updated.IncompleteRecheckScopes, updated.WarningCount, updated.Warnings, updated.AllocatedBytes, updated.LogicalBytes, Opportunities = _rows.Count });
        if (updated.IncompleteRecheckScopes.Count > 0)
        {
            string result = background ? note + " " : "";
            MarkScanStale(result + "Readable items refreshed. Some locations are unavailable; earlier values kept where available. See scan details.");
            TreeNote.Text = "Partial refresh · Some locations unavailable";
        }
        else if (_scanStale) MarkScanStale(note + " Other affected locations remain out of date. Recheck them or rescan.");
        UpdateSelection();
        RestoreTreeViewport(viewport);
        RestoreExplorerFocus(focus);
        return true;
    }

    private List<(int Link, EntryRemoval Removal)> RetainRemovedRows(ScanSnapshot updated, IReadOnlyList<ScanRecheckRequest> requests)
    {
        var retained = new List<(int, EntryRemoval)>();
        if (_explorer is not { } rows) return retained;
        foreach (var (oldLink, removal) in rows.RemovedLinks)
        {
            string path = rows.Scan.EntryPath(oldLink)!;
            if (updated.FindEntry(path) is not { } link || updated.EntryPath(link) != path) continue;
            var previous = rows.Scan.GetMetadata(oldLink);
            var current = updated.GetMetadata(link);
            if (previous.NativeIdLow is null || previous.NativeIdLow != current.NativeIdLow || previous.NativeIdHigh != current.NativeIdHigh) continue;
            // Partial refreshes can keep an earlier name when its parent was
            // skipped or unreadable. A successful re-read can show a restore.
            string? parent = Path.GetDirectoryName(path);
            if (!requests.Any(CoversName) || updated.IncompleteRecheckScopes.Any(CoversName)) retained.Add((link, removal));

            bool CoversName(ScanRecheckRequest scope) => scope.Path.Equals(path, StringComparison.Ordinal)
                || scope.Path.Equals(parent, StringComparison.Ordinal)
                || scope.Recursive && path.StartsWith(Path.EndsInDirectorySeparator(scope.Path)
                    ? scope.Path : scope.Path + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
        return retained;
    }

    private void Window_Activated(object? sender, EventArgs e)
    {
        if (_explorerRecheckPath is null) return;
        _explorerReturnPending = true;
        DrainExplorerRecheck();
    }

    private async void DrainExplorerRecheck()
    {
        if (_openingPath || !_explorerReturnPending) return;
        if (_explorerRecheckPath is not { } path || _snapshot is not { } scan || !CanOpenEntryMenu(scan)) return;
        _explorerRecheckPath = null; _explorerReturnPending = false;
        await RecheckFolderAsync(path);
    }

    private void ShowActionLogError(ScanLog log)
    {
        if (log.Error is null) return;
        BackendStatusText.Visibility = Visibility.Visible;
        BackendStatusText.Text += $" · Logging unavailable: {log.Error}";
    }
}
