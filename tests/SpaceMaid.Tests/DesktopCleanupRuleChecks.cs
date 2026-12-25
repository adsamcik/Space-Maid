using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SpaceMaid.App;
using SpaceMaid.Core.Analysis;
using SpaceMaid.Core.Scanning;
using Xunit;

namespace SpaceMaid.Tests;

public sealed partial class DesktopTests
{
    private static void CheckCleanupAdministratorRetry(MainWindow window, Application app, string artifactRoot)
    {
        using var fixture = new TestDirectory();
        var project = CleanupRulePlanTests.Project(fixture.Path, "permission-retry", 60);
        using var permissions = new RecyclePermissionFixture(project.Output);
        var scan = Finish(new VolumeScanner().ScanAsync(fixture.Path, preferFast: false));
        var findings = DeveloperOpportunityFixture.Find(scan);
        FinishTask(window.InitializeExplorerAsync(scan, findings, default));
        typeof(MainWindow).GetMethod("PublishOpportunities", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [scan, findings, OpportunityGrouping.Build(scan, findings), null, null, false]);
        ((RadioButton)window.FindName("OpportunitiesTab")).IsChecked = true;
        var workspace = OpenWorkspaceReview(window, 3);
        Assert.Single(workspace.Prepared!.Plan.Preview.Locations);

        bool reviewed = false;
        Exception? failure = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        timer.Tick += (_, _) =>
        {
            var dialog = app.Windows.OfType<RecycleFolderWindow>().FirstOrDefault(candidate => candidate.IsVisible);
            if (dialog is null) return;
            timer.Stop();
            try
            {
                Assert.Equal(project.Output, ((TextBox)dialog.FindName("TargetPath")).Text);
                Assert.Equal("Retry with administrator permission", ((Button)dialog.FindName("RecycleButton")).Content);
                Render(dialog, Path.Join(artifactRoot, "artifacts", "ui", "cleanup-administrator-retry.png"), 520, 310);
                reviewed = true;
            }
            catch (Exception error) { failure = error; }
            finally { dialog.Close(); }
        };
        timer.Start();
        try
        {
            ((Button)workspace.FindName("CleanupButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => workspace.Result is not null && workspace.RunTask is null, TimeSpan.FromSeconds(25));
        }
        finally { timer.Stop(); }
        if (failure is not null) throw failure;
        Assert.True(reviewed);
        Assert.Equal(0, workspace.Result!.RecycledCount);
        Assert.True(Directory.Exists(project.Output));
        Assert.Equal("authored source", File.ReadAllText(project.Source));
    }

    private static void CheckRuleCleanupRun(MainWindow window, Application app, string artifactRoot)
    {
        using var fixture = new TestDirectory();
        var old = CleanupRulePlanTests.Project(fixture.Path, "old", 60);
        var newer = CleanupRulePlanTests.Project(fixture.Path, "newer", 10);
        var recent = CleanupRulePlanTests.Project(fixture.Path, "recent", 0);
        var scanning = new VolumeScanner().ScanAsync(fixture.Path, preferFast: false);
        PumpUntil(() => scanning.IsCompleted, TimeSpan.FromSeconds(5)); var scan = scanning.GetAwaiter().GetResult();
        var findings = DeveloperOpportunityFixture.Find(scan);
        var loading = window.InitializeExplorerAsync(scan, findings, default);
        PumpUntil(() => loading.IsCompleted, TimeSpan.FromSeconds(5)); loading.GetAwaiter().GetResult();
        typeof(MainWindow).GetMethod("PublishOpportunities", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [scan, findings, OpportunityGrouping.Build(scan, findings), null, null, false]);
        ((RadioButton)window.FindName("OpportunitiesTab")).IsChecked = true;
        ((TextBox)OpportunityControl(window, "BuildKeepRecentDaysBox")).Text = "3"; Assert.True(window.SaveBuildRetention());
        var workspace = OpenWorkspaceReview(window, 3);
        Assert.DoesNotContain(app.Windows.OfType<ReviewWindow>(), candidate => candidate.IsVisible);
        var action = (Button)workspace.FindName("CleanupButton");
        var days = (TextBox)workspace.FindName("DaysBox");
        var mode = (ComboBox)workspace.FindName("ActionBox");
        Assert.Equal(2, workspace.Prepared!.Plan.Preview.Locations.Count);
        Assert.Equal(Visibility.Collapsed, ((Border)workspace.FindName("InspectorHost")).Visibility);
        ((Expander)workspace.FindName("MoreOptions")).IsExpanded = true;
        window.UpdateLayout();
        days.Text = "30"; WaitForWorkspacePlan(workspace, 30);
        Assert.Single(workspace.Prepared!.Plan.Preview.Locations);
        mode.SelectedIndex = 1; WaitForWorkspacePlan(workspace, 30, action: BuildCleanupAction.PermanentlyDelete);
        Assert.Equal(Visibility.Visible, ((TextBlock)workspace.FindName("PermanentText")).Visibility);
        Assert.Contains("permanent", action.Content.ToString());
        ((Button)workspace.FindName("InspectButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var inspector = Assert.IsType<CleanupInspector>(((Border)workspace.FindName("InspectorHost")).Child);
        Assert.True(((RadioButton)inspector.FindName("ListTab")).IsChecked);
        ((RadioButton)inspector.FindName("ListTab")).IsChecked = true;
        var list = (ListBox)inspector.FindName("FolderList");
        list.SelectedItem = list.Items.Cast<CleanupInspectionEntry>().Single(row => row.Location.Path == old.Output);
        ((Button)inspector.FindName("IncludeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(action.IsEnabled);
        ((Button)workspace.FindName("InspectButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        days.Text = "7"; WaitForWorkspacePlan(workspace, 7, action: BuildCleanupAction.PermanentlyDelete);
        Assert.StartsWith("Delete 1 ", action.Content.ToString());
        ((Button)workspace.FindName("InspectButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ((RadioButton)inspector.FindName("ListTab")).IsChecked = true;
        var omitted = list.Items.Cast<CleanupInspectionEntry>().Single(row => row.Location.Path == old.Output);
        Assert.False(omitted.Included); list.SelectedItem = omitted;
        ((Button)inspector.FindName("IncludeButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(action.IsEnabled);
        ((Button)workspace.FindName("InspectButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        days.Text = "0";
        PumpUntil(() => ((TextBlock)workspace.FindName("NoticeText")).Text.Contains("1–365"), TimeSpan.FromSeconds(5));
        Assert.False(action.IsEnabled);
        days.Text = "30"; WaitForWorkspacePlan(workspace, 30, action: BuildCleanupAction.PermanentlyDelete);
#pragma warning disable WPF0001
        foreach (var theme in new[] { ThemeMode.Light, ThemeMode.Dark })
        {
            app.ThemeMode = theme; string suffix = theme == ThemeMode.Light ? "light" : "dark";
            foreach (var size in new[] { (1220, 940), (1020, 820) })
            {
                foreach (string value in new[] { "3", "30", "365" })
                {
                    days.Text = value; WaitForWorkspacePlan(workspace, int.Parse(value, System.Globalization.CultureInfo.InvariantCulture), requireIncluded: value != "365", action: BuildCleanupAction.PermanentlyDelete);
                    days.BringIntoView(); window.UpdateLayout();
                    Assert.True(days.Focus(), $"Retention field could not focus (loaded={days.IsLoaded}, visible={days.IsVisible}, enabled={days.IsEnabled}).");
                    days.CaretIndex = days.Text.Length;
                    Render(window, Path.Join(artifactRoot, "artifacts", "ui", $"cleanup-rules-edit-{suffix}-{size.Item1}-{value}.png"), size.Item1, size.Item2);
                    AssertRetentionDigitsVisible(days);
                }
            }
        }
#pragma warning restore WPF0001
        days.Text = "30"; WaitForWorkspacePlan(workspace, 30, action: BuildCleanupAction.PermanentlyDelete);
        action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpUntil(() => workspace.Result is not null && workspace.RunTask is null, TimeSpan.FromSeconds(25));
        var result = Assert.IsType<CleanupBatchResult>(workspace.Result);
        Assert.Equal(1, result.DeletedCount); Assert.Equal(0, result.RecycledCount);
        Assert.False(Directory.Exists(old.Output)); Assert.True(Directory.Exists(newer.Output)); Assert.True(Directory.Exists(recent.Output));
        Assert.Equal(Visibility.Visible, ((StackPanel)workspace.FindName("ResultPanel")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((Button)workspace.FindName("ReviewRemainingButton")).Visibility);
        Assert.Contains("deleted permanently", ((TextBlock)workspace.FindName("ResultHeadline")).Text);
        Assert.Contains("2 kept", ((TextBlock)window.FindName("StatusText")).Text);
        Assert.DoesNotContain("skipped", ((TextBlock)window.FindName("StatusText")).Text);
        Render(window, Path.Join(artifactRoot, "artifacts", "ui", "cleanup-rule-results.png"), 1220, 940);
        foreach (var project in new[] { old, newer, recent }) Assert.Equal("authored source", File.ReadAllText(project.Source));
        string log = File.ReadAllText(Assert.IsType<string>(((Button)window.FindName("OpenLogButton")).ToolTip));
        Assert.Equal(1, log.Split('\n').Count(line => line.Contains("\"Event\":\"cleanup-confirmed\"")));
        Assert.Equal(30, Assert.Single(workspace.Store.LoadRuns(), record => record.Definition.DiscoveryRootPath == fixture.Path).Definition.InactiveDays);
        Assert.Equal("30", days.Text); Assert.Equal(3, window.CurrentBuildPolicy.KeepRecentDays);
    }

    private static void AssertRetentionDigitsVisible(TextBox field)
    {
        Assert.True(field.IsKeyboardFocusWithin);
        var host = Assert.IsAssignableFrom<FrameworkElement>(field.Template.FindName("PART_ContentHost", field));
        var first = field.GetRectFromCharacterIndex(0);
        var last = field.GetRectFromCharacterIndex(field.Text.Length - 1, trailingEdge: true);
        Assert.False(first.IsEmpty); Assert.False(last.IsEmpty);
        var viewport = new Rect(host.TranslatePoint(new Point(), field), host.RenderSize);
        Assert.InRange(first.Left, viewport.Left - 1, viewport.Right);
        Assert.InRange(last.Right, first.Left, viewport.Right + 1);
        foreach (var clear in Descendants(field).OfType<System.Windows.Controls.Primitives.ButtonBase>().Where(button => button.IsVisible))
        {
            var bounds = new Rect(clear.TranslatePoint(new Point(), field), clear.RenderSize);
            Assert.True(last.Right <= bounds.Left, "The retention digits overlap the clear button.");
        }
    }

    private static void CheckNestedRuleExclusions(Application app)
    {
        using var fixture = new TestDirectory();
        string environment = Directory.CreateDirectory(Path.Join(fixture.Path, ".venv")).FullName;
        File.WriteAllText(Path.Join(environment, "pyvenv.cfg"), "home = fixture");
        string cache = Directory.CreateDirectory(Path.Join(environment, "__pycache__")).FullName;
        File.WriteAllText(Path.Join(cache, "module.pyc"), "owned cache");
        CleanupRulePlanTests.Project(fixture.Path, "build", 60);
        BuildActivityFixture.AgeProject(fixture.Path, 60);
        var scanning = new VolumeScanner().ScanAsync(fixture.Path, preferFast: false);
        PumpUntil(() => scanning.IsCompleted, TimeSpan.FromSeconds(5)); var scan = scanning.GetAwaiter().GetResult();
        var basis = CleanupPlanner.PrepareRuleCandidates(scan, DeveloperOpportunityFixture.Find(scan), discover: DeveloperOpportunityFixture.Find);
        var plan = CleanupPlanner.ReviewRules(basis, new(14), BuildCleanupAction.Recycle, DeveloperOpportunityFixture.Find);
        CleanupPlan? chosen = null; int executions = 0;
        var dialog = new ReviewWindow(plan, "Owned fixtures · simulated grouped results", (approved, _, _) =>
        {
            executions++; chosen = approved;
            return Task.FromResult(new CleanupBatchResult(approved.Preview.Locations.Select(item =>
                new CleanupLocationResult(item, CleanupOutcome.Recycled, "Simulated ancestor result")).ToArray(), null));
        });
        dialog.EnableRuleReview(basis, DeveloperOpportunityFixture.Find, false);
        dialog.ShowActivated = false; dialog.ShowInTaskbar = false; dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.Left = -10000; dialog.Top = -10000; dialog.Show();
        try
        {
            var action = (Button)dialog.FindName("CleanupButton");
            PumpUntil(() => action.IsEnabled, TimeSpan.FromSeconds(5));
            var rules = ((ItemsControl)dialog.FindName("RuleList")).Items.Cast<CleanupRuleReviewRow>().ToArray();
            var parent = rules.Single(rule => rule.Title.Contains("environment", StringComparison.OrdinalIgnoreCase));
            parent.Checked = true; PumpUntil(() => action.IsEnabled, TimeSpan.FromSeconds(5));
            ((Button)dialog.FindName("InspectFoldersButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var list = (ListBox)dialog.FindName("LocationList");
            list.Items.Cast<CleanupReviewRow>().Single(row => row.Path == cache).Selected = false;
            ((RadioButton)dialog.FindName("ManualFilter")).IsChecked = true;
            Assert.False(list.Items.Cast<CleanupReviewRow>().Single(row => row.Path == environment).Selected);
            ((RadioButton)dialog.FindName("ReadyFilter")).IsChecked = true;
            ((CheckBox)dialog.FindName("VisibleSelection")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((CheckBox)dialog.FindName("VisibleSelection")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ((Button)dialog.FindName("BackToRulesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            rules.Single(rule => rule.IsBuildRule).KeepDays = "30";
            PumpUntil(() => ((TextBlock)dialog.FindName("EstimateText")).Text != "…", TimeSpan.FromSeconds(5));
            Assert.False(action.IsEnabled); // Explicit bulk exclusions survive the rule edit.
            rules.Single(rule => rule.IsBuildRule).Checked = true;
            ((Button)dialog.FindName("InspectFoldersButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            foreach (var row in list.Items.Cast<CleanupReviewRow>()) row.Selected = true;
            ((RadioButton)dialog.FindName("ManualFilter")).IsChecked = true;
            list.Items.Cast<CleanupReviewRow>().Single(row => row.Path == environment).Selected = true;
            ((Button)dialog.FindName("BackToRulesButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => action.IsEnabled, TimeSpan.FromSeconds(5));
            action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => dialog.Result is not null, TimeSpan.FromSeconds(5));
            Assert.Equal(1, executions); Assert.NotNull(chosen);
            Assert.Contains(chosen.Targets, target => target.Path == environment);
            Assert.DoesNotContain(chosen.Targets, target => target.Path == cache);
            ((RadioButton)dialog.FindName("ReadyFilter")).IsChecked = true;
            Assert.True(list.Items.Cast<CleanupReviewRow>().Single(row => row.Path == cache).IsRecycled);
            Assert.Equal("owned cache", File.ReadAllText(Path.Join(cache, "module.pyc"))); // Simulation only.
        }
        finally { dialog.Close(); }
    }

    private static void CheckManyCleanupRules(string artifactRoot)
    {
        using var fixture = new TestDirectory();
        for (int index = 0; index < 300; index++) CleanupRulePlanTests.Project(fixture.Path, $"Atlas-{index:D3}", 60);
        string node = Directory.CreateDirectory(Path.Join(fixture.Path, "Orbit-web")).FullName;
        File.WriteAllText(Path.Join(node, "package.json"), "{}");
        string modules = Directory.CreateDirectory(Path.Join(node, "node_modules")).FullName;
        File.WriteAllBytes(Path.Join(modules, "package.js"), new byte[8192]);
        string environment = Directory.CreateDirectory(Path.Join(fixture.Path, "Speech-tools", ".venv")).FullName;
        File.WriteAllText(Path.Join(environment, "pyvenv.cfg"), "home = fixture");
        File.WriteAllBytes(Path.Join(environment, "library.dat"), new byte[16384]);
        BuildActivityFixture.AgeProject(fixture.Path, 60);
        var scanning = new VolumeScanner().ScanAsync(fixture.Path, preferFast: false);
        PumpUntil(() => scanning.IsCompleted, TimeSpan.FromSeconds(10)); var scan = scanning.GetAwaiter().GetResult();
        var basis = CleanupPlanner.PrepareRuleCandidates(scan, DeveloperOpportunityFixture.Find(scan), discover: DeveloperOpportunityFixture.Find);
        var plan = CleanupPlanner.ReviewRules(basis, new(30), BuildCleanupAction.Recycle, DeveloperOpportunityFixture.Find);
        var dialog = new ReviewWindow(plan, "Owned many-project fixture · Preview only", (_, _, _) => throw new InvalidOperationException("Preview must not execute."));
        dialog.EnableRuleReview(basis, DeveloperOpportunityFixture.Find, false);
        dialog.ShowActivated = false; dialog.ShowInTaskbar = false; dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.Left = -10000; dialog.Top = -10000; dialog.Show();
        try
        {
            PumpUntil(() => ((Button)dialog.FindName("CleanupButton")).IsEnabled, TimeSpan.FromSeconds(5));
            var rules = ((ItemsControl)dialog.FindName("RuleList")).Items.Cast<CleanupRuleReviewRow>().ToArray();
            Assert.Equal(3, rules.Length); Assert.Contains("300 included", rules.Single(rule => rule.IsBuildRule).Effect);
            Assert.False(rules.Single(rule => rule.Title.Contains("environment", StringComparison.OrdinalIgnoreCase)).Checked);
            Render(dialog, Path.Join(artifactRoot, "artifacts", "ui", "cleanup-many-rules.png"), 980, 720);
            Render(dialog, Path.Join(artifactRoot, "artifacts", "ui", "cleanup-many-rules-compact.png"), 760, 520);
            Assert.Equal(Visibility.Collapsed, ((Grid)dialog.FindName("FolderBrowser")).Visibility);
        }
        finally { dialog.Close(); }
    }
}
