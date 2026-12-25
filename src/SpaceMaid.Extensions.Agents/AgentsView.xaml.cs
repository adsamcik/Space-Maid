using SpaceMaid.Core.IO;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace SpaceMaid.Extensions.Agents;

public partial class AgentsView : UserControl, SpaceMaid.Extensions.Contracts.IOptimizationWorkflowView
{
    private readonly CancellationToken _lifetime;
    private CancellationTokenSource? _work;
    public bool IsOptimizationBusy => _work is not null || OpenCodeView.IsOptimizationBusy;
    public bool OpenOptimizationWorkflow(string workflowId)
    {
        if (IsOptimizationBusy || _lifetime.IsCancellationRequested || workflowId is not ("history" or "opencode")) return false;
        AgentTabs.SelectedIndex = workflowId == "history" ? 0 : 1;
        if (workflowId == "history") InspectButton.Focus(); else OpenCodeView.FocusInspection();
        return true;
    }
    private Task? _operation;
    private Window? _owner;
    private bool _recycling, _changingSource;
    private bool _inspectionCurrent;
    private string? _lastCleanupDetails;
    private string? _reviewProblem;
    private int _observedAge = 30;
    private readonly Dictionary<int, string> _homes = [];
    internal Func<IReadOnlyList<AgentHome>, int, CancellationToken, Task<AgentHistorySnapshot>> Inspector { get; set; }
    internal Func<IReadOnlyList<AgentHistoryItem>, int, CancellationToken, Task<AgentHistoryPlan>> Preparer { get; set; }
    internal Func<AgentHistoryPlan, nint, CancellationToken, Task<AgentHistoryResult>> Executor { get; set; }

    internal AgentsView(CancellationToken lifetime) : this(lifetime, DiskAccess.Default) { }
    internal AgentsView(CancellationToken lifetime, DiskAccess files)
    {
        Inspector = (homes, days, token) => AgentHistoryCleanup.InspectAsync(files, homes, days, token);
        Preparer = (items, days, token) => Task.Run(() => AgentHistoryCleanup.Prepare(files, items, days, token), token);
        Executor = (plan, owner, token) => AgentHistoryCleanup.ExecuteInteractiveAsync(files, plan, owner, token, ConfirmAdministratorRetryAsync);
        _lifetime = lifetime; InitializeComponent(); OpenCodeView.Initialize(lifetime);
        Loaded += (_, _) => AttachOwner();
        Unloaded += (_, _) => { if (!_recycling) { _work?.Cancel(); DetachOwner(); } };
    }

    private Task<bool> ConfirmAdministratorRetryAsync(AgentHistoryItem item, CancellationToken token)
        => Dispatcher.InvokeAsync(() =>
        {
            if (!IsLoaded || token.IsCancellationRequested) return false;
            var review = new AgentHistoryPreview(new AgentHistoryPlan([item], _observedAge), administratorRetry: true)
                { Owner = Window.GetWindow(this) };
            using var registration = token.Register(() => Dispatcher.InvokeAsync(() =>
            {
                if (review.IsVisible) review.Close();
            }));
            return review.ShowDialog() == true && !token.IsCancellationRequested;
        }, System.Windows.Threading.DispatcherPriority.Normal, token).Task;
    private void AttachOwner()
    {
        Window? owner = Window.GetWindow(this);
        if (ReferenceEquals(owner, _owner)) return;
        DetachOwner(); _owner = owner;
        if (_owner is not null) _owner.Closing += Owner_Closing;
    }
    private void DetachOwner()
    { if (_owner is not null) _owner.Closing -= Owner_Closing; _owner = null; }
    private void Owner_Closing(object? sender, CancelEventArgs e)
    { if (_recycling) { e.Cancel = true; StatusText.Text = "Wait for Windows recycling to finish before closing the app."; } }
    private void Source_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (HomeRow is null || HomeBox is null) return;
        _changingSource = true;
        try
        {
            HomeRow.Visibility = ToolPicker.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (ToolPicker.SelectedIndex > 0)
                HomeBox.Text = _homes.GetValueOrDefault(ToolPicker.SelectedIndex)
                    ?? "";
        }
        finally { _changingSource = false; }
        Invalidate();
    }
    private void Home_Changed(object sender, TextChangedEventArgs e)
    {
        if (_changingSource || ToolPicker is null || ToolPicker.SelectedIndex <= 0) return;
        _homes[ToolPicker.SelectedIndex] = HomeBox.Text; Invalidate();
    }
    private void Age_Changed(object sender, TextChangedEventArgs e) => Invalidate();
    private void Invalidate()
    {
        if (HistoryList is null) return;
        _work?.Cancel(); _inspectionCurrent = false; ReviewButton.IsEnabled = false;
        StatusText.Text = "Source changed. Inspect history to refresh the list." + RetainedResultsNote();
        UpdateSelection();
    }
    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose this agent's home folder" };
        if (picker.ShowDialog(Window.GetWindow(this)) == true) HomeBox.Text = picker.FolderName;
    }
    private IReadOnlyList<AgentHome> CurrentHomes()
    {
        if (ToolPicker.SelectedIndex <= 0) return AgentHistoryCleanup.DefaultHomes();
        var tool = (AgentTool)(ToolPicker.SelectedIndex - 1);
        return string.IsNullOrWhiteSpace(HomeBox.Text) ? AgentHistoryCleanup.DefaultHomes().Where(home => home.Tool == tool).ToArray()
            : [new(tool, HomeBox.Text)];
    }
    private int CurrentAge()
    {
        if (!int.TryParse(AgeBox.Text, out int days) || days is < 1 or > 3650)
            throw new InvalidOperationException("Enter an age from 1 through 3650 days.");
        return days;
    }
    private async void Inspect_Click(object sender, RoutedEventArgs e) => await InspectAsync();
    internal Task InspectAsync() => RunAsync(async token =>
    {
        _inspectionCurrent = false; UpdateSelection();
        var sources = CurrentHomes(); int age = CurrentAge();
        StatusText.Text = "Inspecting agent file metadata…" + RetainedResultsNote();
        var snapshot = await Inspector(sources, age, token); token.ThrowIfCancellationRequested();
        var selected = HistoryList.SelectedItems.Cast<AgentHistoryItem>().Select(item => (item.Home.Tool, item.Path, item.Identity)).ToHashSet();
        _observedAge = age; _inspectionCurrent = true; HistoryList.ItemsSource = snapshot.Items;
        foreach (var item in snapshot.Items)
            if (selected.Contains((item.Home.Tool, item.Path, item.Identity))) HistoryList.SelectedItems.Add(item);
        StatusText.Text = $"{snapshot.Items.Count:N0} {(snapshot.Items.Count == 1 ? "item" : "items")} last changed at least {age:N0} days ago";
        ShowDiagnostics(string.Join(Environment.NewLine, snapshot.Warnings));
        if (snapshot.Warnings.Count > 0) StatusText.Text += " · Some paths were kept or not inspected; see details";
    });
    private async void Review_Click(object sender, RoutedEventArgs e) => await ReviewCleanupAsync();
    internal Task ReviewCleanupAsync()
    {
        var selected = HistoryList.SelectedItems.Cast<AgentHistoryItem>().ToArray();
        if (!_inspectionCurrent || selected.Length == 0) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            StatusText.Text = "Rechecking selected items and related session activity…";
            AgentHistoryPlan plan;
            try { plan = await Preparer(selected, _observedAge, token); token.ThrowIfCancellationRequested(); }
            catch (Exception error) when (AgentHistoryCleanup.Expected(error))
            {
                _reviewProblem = "No cleanup started.\n" + AgentHistoryCleanup.DescribeFailure(error)
                    + "\nInspect history, deselect the affected item, then review the intended subset again.";
                throw;
            }
            var preview = new AgentHistoryPreview(plan) { Owner = Window.GetWindow(this) };
            if (preview.ShowDialog() != true) { StatusText.Text = "Cleanup cancelled. No files moved."; return; }
            token.ThrowIfCancellationRequested(); _recycling = true; AttachOwner();
            _inspectionCurrent = false;
            StatusText.Text = "Moving the confirmed items to the Recycle Bin…";
            var result = await Executor(plan, new WindowInteropHelper(Window.GetWindow(this)).Handle, token);
            var scroll = HistoryScroll(HistoryList);
            double vertical = scroll?.VerticalOffset ?? 0, horizontal = scroll?.HorizontalOffset ?? 0;
            var sorts = HistoryList.Items.SortDescriptions.ToArray();
            var selectedIdentities = HistoryList.SelectedItems.Cast<AgentHistoryItem>().Select(item => (item.Path, item.Identity)).ToHashSet();
            var receipts = result.Receipts.ToDictionary(receipt => (receipt.Item.Path, receipt.Item.Identity));
            var rows = HistoryList.Items.Cast<AgentHistoryItem>().Select(item => receipts.TryGetValue((item.Path, item.Identity), out var receipt)
                ? item with { CleanupStatus = receipt.Status } : item).ToArray();
            HistoryList.ItemsSource = rows;
            foreach (var sort in sorts) HistoryList.Items.SortDescriptions.Add(sort);
            foreach (var item in rows.Where(item => selectedIdentities.Contains((item.Path, item.Identity)))) HistoryList.SelectedItems.Add(item);
            HistoryList.UpdateLayout(); scroll?.ScrollToVerticalOffset(vertical); scroll?.ScrollToHorizontalOffset(horizontal);
            _lastCleanupDetails = result.Message + (result.Details.Length == 0 ? "" : "\n" + result.Details);
            _reviewProblem = null;
            ShowDiagnostics("");
            StatusText.Text = result.Message + RetainedResultsNote();
        });
    }
    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (_work is not null || _lifetime.IsCancellationRequested) return;
        using var work = CancellationTokenSource.CreateLinkedTokenSource(_lifetime); _work = work;
        InspectButton.IsEnabled = ToolPicker.IsEnabled = AgeBox.IsEnabled = HomeRow.IsEnabled = ReviewButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        _operation = CoreAsync();
        try { await _operation; }
        finally
        {
            _operation = null; _work = null; _recycling = false;
            InspectButton.IsEnabled = ToolPicker.IsEnabled = AgeBox.IsEnabled = HomeRow.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed; UpdateSelection();
            if (!IsLoaded) DetachOwner();
        }
        async Task CoreAsync()
        {
            try { await action(work.Token); }
            catch (Exception error) when (AgentHistoryCleanup.Expected(error))
            {
                _inspectionCurrent = false;
                string problem = AgentHistoryCleanup.DescribeFailure(error);
                bool untouched = AgentHistoryCleanup.FailedBeforeExecution(error);
                if (_recycling && untouched) _reviewProblem = "No cleanup started.\n" + problem;
                else if (_recycling) _lastCleanupDetails = "Recycling outcome could not be confirmed.\n" + problem;
                ShowDiagnostics(problem);
                StatusText.Text = (untouched ? "No cleanup started. " + problem + " Inspect history and review a new selection."
                    : _recycling ? "Recycling stopped or could not be confirmed. Inspect the files again before retrying."
                    : error is OperationCanceledException ? "Cancelled. No cleanup started." : problem) + RetainedResultsNote();
            }
        }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => _work?.Cancel();
    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => UpdateSelection();
    private void ShowDiagnostics(string current) => DiagnosticText.Text = string.Join("\n\n", new[]
    {
        current, _reviewProblem is null ? null : "Previous review\n" + _reviewProblem,
        _lastCleanupDetails is null ? null : "Last cleanup attempt\n" + _lastCleanupDetails
    }.Where(value => !string.IsNullOrEmpty(value)));
    private static ScrollViewer? HistoryScroll(DependencyObject element)
    {
        if (element is ScrollViewer viewer) return viewer;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
            if (HistoryScroll(VisualTreeHelper.GetChild(element, index)) is { } child) return child;
        return null;
    }
    private string RetainedResultsNote() => !_inspectionCurrent && HistoryList.ItemsSource is not null
        ? " Previous inspection retained · Out of date. Inspect history before cleanup." : "";
    private void UpdateSelection()
    {
        if (DetailsText is null || ReviewButton is null) return;
        var selected = HistoryList.SelectedItems.Cast<AgentHistoryItem>().ToArray();
        ReviewButton.IsEnabled = _work is null && _inspectionCurrent && selected.Length is > 0 and <= 500;
        DetailsText.Text = selected.Length == 1 ? selected[0].Scope + " · " + selected[0].Path : selected.Length > 0
            ? $"{selected.Length:N0} items selected · {AgentHistoryCleanup.Size(selected.Sum(item => item.Bytes))} observed · Review at most 500 at once"
            : "Choose files to review. Age identifies candidates; it does not prove they are unused.";
        if (!_inspectionCurrent && HistoryList.ItemsSource is not null)
            DetailsText.Text = "Previous inspection · Out of date. Inspect history to enable cleanup.\n" + DetailsText.Text;
    }
    internal async Task ShutdownAsync()
    { _work?.Cancel(); if (_operation is { } operation) await operation; await OpenCodeView.ShutdownAsync(); DetachOwner(); }
}
