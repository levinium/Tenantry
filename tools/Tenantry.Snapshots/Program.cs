using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Tenantry.App;
using Tenantry.App.Services;
using Tenantry.Core.Directory;
using Tenantry.Core.Tenancy;
using Tenantry.ViewModels;
using Tenantry.ViewModels.Lists;

// tenantry-snapshots <output folder>
//
// Renders each screen in light and dark themes. Demo data and fictional profiles only.
//
// Everything runs synchronously on this (the UI) thread. The headless platform has no message
// loop: an await would resume on a pool thread, where every Avalonia call is illegal, and the
// first version of this tool hung exactly that way. Work is settled by pumping the dispatcher
// and ticking the render timer by hand instead.

var output = Path.GetFullPath(args.FirstOrDefault() ?? "snapshots");
Directory.CreateDirectory(output);

AppBuilder.Configure<App>()
    .UseSkia()
    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
    .WithInterFont()
    .SetupWithoutStarting();
// The tray's clean result closes itself after a delay; here that would land on a pool thread.
Tenantry.ViewModels.Editing.PendingChangesViewModel.DefaultSuccessLingers = TimeSpan.FromDays(1);

if (args.Contains("--behavior-check"))
{
    // Typing then pausing pushes a focus-bound box's text to the view model, without Enter or leaving.
    var probe = new IdleProbe();
    var box = new TextBox { DataContext = probe };
    box.Bind(TextBox.TextProperty, new Avalonia.Data.Binding(nameof(IdleProbe.Text)) { UpdateSourceTrigger = Avalonia.Data.UpdateSourceTrigger.LostFocus, Mode = Avalonia.Data.BindingMode.TwoWay });
    Tenantry.App.Controls.EditCommit.SetIdle(box, true);
    var probeWindow = new Window { Content = new StackPanel { Children = { box, new Button() } } };
    probeWindow.Show();
    box.Focus();
    Settle();
    probeWindow.KeyTextInput("25");
    Settle();
    var beforePause = probe.Text;
    var waited = System.Diagnostics.Stopwatch.StartNew();
    // Timers only run inside a real dispatcher loop, not when jobs are pumped by hand.
    using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
    {
        probe.PropertyChanged += (_, _) => stop.Cancel();
        Dispatcher.UIThread.MainLoop(stop.Token);
    }
    Console.WriteLine($"box text '{box.Text}'; focused {box.IsFocused}; before pause '{beforePause}'; after {waited.ElapsedMilliseconds} ms '{probe.Text}'");
    var passed = beforePause == "" && probe.Text == "25";
    Console.WriteLine(passed ? "IDLE CHECK PASSED" : "IDLE CHECK FAILED");
    // Then every pop-up that triggers an action, clicked through for real.
    var interactions = InteractionChecks.Run();
    return passed && interactions == 0 ? 0 : 1;
}

if (args.Contains("--crawl"))
    return Crawler.Run();

var demoTenant = new TenantConnector().ConnectDemo();
// No waiting anywhere: with no message loop, a delayed continuation would land on a worker thread.
if (demoTenant.Directory is Tenantry.Demo.DemoTenantDirectory demoDirectory)
    demoDirectory.CheckTakes = TimeSpan.Zero;
MainViewModel.PreviewSettle = TimeSpan.Zero;
Tenantry.ViewModels.Records.RecordFreshness.SettleAfter = TimeSpan.FromHours(1);
var connector = new SnapshotConnector(demoTenant);

// --manage-popups: every Manage popup from a person's preview (and each page inside Mail and
// Security), in both themes, at a full-size and a small window. For reviewing the popups by eye.
if (args.Contains("--manage-popups"))
{
    foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
    {
        Application.Current!.RequestedThemeVariant = theme;
        var suffix = theme == ThemeVariant.Light ? "light" : "dark";
        var demo = connector.ConnectDemo();
        var main = new MainViewModel(demo with
        {
            IsDemo = false,
            ListState = new Tenantry.Core.Lists.MemoryListStateStore(),
            Changes = new Tenantry.Core.Changes.ChangePipeline(new NoopExecutor(), new Tenantry.Core.Changes.ChangeLog(new Tenantry.Core.Cache.MemoryEntityStore()),
                new Tenantry.Core.Changes.MemoryTestModeStore(true), demo.Account),
        }, () => { });
        main.Users.LoadAsync().GetAwaiter().GetResult();
        main.Users.PreviewRow(main.Users.Rows[1]);
        var person = (UserDetailViewModel)main.Users.PreviewModel!;
        var n = 0;
        foreach (var row in person.ManageRows)
        {
            n++;
            person.ManageCommand.Execute(row);
            row.LoadAsync().GetAwaiter().GetResult();
            var slug = $"manage-{n:00}-{new string(row.Title.Where(char.IsLetter).ToArray()).ToLowerInvariant()}";
            if (row is Tenantry.ViewModels.Records.MailSection mail)
                foreach (var p in Tenantry.ViewModels.Records.MailSection.Pages)
                {
                    mail.SelectedPage = p.Page;
                    Settle();
                    Render(main, $"{slug}-{p.Page.ToString().ToLowerInvariant()}-{suffix}");
                }
            else if (row is Tenantry.ViewModels.Records.SecuritySection security)
                foreach (var p in Tenantry.ViewModels.Records.SecuritySection.Pages)
                {
                    security.SelectedPage = p.Page;
                    Settle();
                    Render(main, $"{slug}-{p.Page.ToString().ToLowerInvariant()}-{suffix}");
                }
            else
                Render(main, $"{slug}-{suffix}");
            // Groups & Access: Add to Group's popup with two ticked (Shift-click would tick the range).
            if (row is Tenantry.ViewModels.Records.GroupsAccessSection access)
                Render(main, $"{slug}-ticking-{suffix}", during: window =>
                {
                    var add = window.GetVisualDescendants().OfType<Tenantry.App.Views.AddButton>().First(a => a.DataContext == access.GroupPicker);
                    var open = add.GetVisualDescendants().OfType<Button>().First();
                    open.Flyout!.ShowAt(open);
                    Settle();
                    access.GroupPicker.Choose(access.GroupPicker.Rows[0]);
                    access.GroupPicker.Choose(access.GroupPicker.Rows[2]);
                });
            if (theme == ThemeVariant.Light)
                Render(main, $"{slug}-small-{suffix}", 1100, 700);
            main.CloseDialog();
        }
    }
    return 0;
}

// --mail-review: Mail & Security for reviewing by eye: each page as it opens, a row previewed,
// record pages, the rule editor (starters, new, existing), message trace searched, adding list
// entries. Both themes.
if (args.Contains("--wide-check"))
{
    // Every area at a very wide window: the content should use the width, not leave a blank strip.
    Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
    var wideMain = new MainViewModel(connector.ConnectDemo(), () => { });
    foreach (var section in wideMain.Sections.ToArray())
    {
        wideMain.SelectedSection = section;
        for (var i = 0; i < 60; i++)
            Settle();
        Render(wideMain, $"w-{section.Key}", width: 2600, height: 900);
    }
    wideMain.SelectedSection = wideMain.Sections.Single(s => s.Key == "mail");
    foreach (var page in Tenantry.ViewModels.MailSecurity.MailSecurityViewModel.Pages)
    {
        wideMain.MailSecurity!.SelectedPage = page;
        for (var i = 0; i < 60; i++)
            Settle();
        Render(wideMain, $"w-mail-{Array.IndexOf(Tenantry.ViewModels.MailSecurity.MailSecurityViewModel.Pages.ToArray(), page)}", width: 2600, height: 900);
    }
    return 0;
}

if (args.Contains("--files-review"))
{
    // Find Files: empty, then a search over a OneDrive and a locked site, with a result previewed.
    foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
    {
        Application.Current!.RequestedThemeVariant = theme;
        var suffix = theme == ThemeVariant.Light ? "light" : "dark";
        var demo = connector.ConnectDemo();
        // --as-demo: as the README's other screenshots look (the demo banner, not Test mode's).
        var asDemo = args.Contains("--as-demo");
        var main = new MainViewModel(asDemo ? demo with { ListState = new Tenantry.Core.Lists.MemoryListStateStore() } : demo with
        {
            IsDemo = false,
            ListState = new Tenantry.Core.Lists.MemoryListStateStore(),
            Changes = new Tenantry.Core.Changes.ChangePipeline(new NoopExecutor(), new Tenantry.Core.Changes.ChangeLog(new Tenantry.Core.Cache.MemoryEntityStore()),
                new Tenantry.Core.Changes.MemoryTestModeStore(true), demo.Account),
        }, () => { });
        Pump(main.InitializeAsync());
        main.SelectedSection = main.Sections.Single(s => s.Key == "sharepoint");
        main.SharePoint.ShowFindFiles();
        Settle();
        Render(main, $"f01-findfiles-empty-{suffix}");
        var find = main.SharePoint.FindFiles!;
        foreach (var site in main.SharePoint.OneDrives.Rows.Cast<SiteSummary>().Take(2))
            find.Add(site);
        find.Add(main.SharePoint.Sites.Rows.Cast<SiteSummary>().First(s => s.OwnerName is null && s.Kind != SiteKind.System && !s.IsArchived));
        find.NameText = "budget";
        find.ShowMore = true;
        foreach (var kind in new[] { "excel", "word" })
            find.Types.Single(t => t.Type.Key == kind).IsOn = true;
        find.ExtensionDraft = "dwg, .psd";
        find.AddExtensionDraft();
        Pump(find.FindCommand.ExecuteAsync(null));
        for (var i = 0; i < 20; i++)
            Settle();
        Render(main, $"f02-findfiles-results-{suffix}");
        find.Results.PreviewRow(find.Results.Rows[0]);
        for (var i = 0; i < 5; i++)
            Settle();
        Render(main, $"f03-findfiles-preview-{suffix}");

        // Step 3: something in a recycle bin, the Give Access To and Copy To forms, and several ticked.
        find.ClearTypesCommand.Execute(null);
        find.NameText = "o";
        Pump(find.FindCommand.ExecuteAsync(null));
        for (var i = 0; i < 20; i++)
            Settle();
        var found = find.Results.Rows.Cast<FoundFile>().ToArray();
        find.Results.PreviewRow(found.First(f => f.IsDeleted));
        for (var i = 0; i < 5; i++)
            Settle();
        Render(main, $"f05-findfiles-bin-{suffix}");
        find.Results.PreviewRow(found.First(f => !f.IsDeleted && !f.IsFolder));
        Settle();
        var actions = ((Tenantry.ViewModels.FoundFilePreviewViewModel)find.Results.PreviewModel!).Actions;
        actions.SharePicker.Browse();
        actions.SharePicker.PickCommand.Execute(actions.SharePicker.Results.First());
        actions.CopyPicker.Browse();
        actions.CopyPicker.PickCommand.Execute(actions.CopyPicker.Results.First());
        for (var i = 0; i < 5; i++)
            Settle();
        Render(main, $"f06-findfiles-share-copy-{suffix}", height: 1300);
        find.Results.SelectedRows = [.. found.Where(f => f.IsDeleted).Take(2), .. found.Where(f => !f.IsDeleted && !f.IsFolder).Take(3)];
        for (var i = 0; i < 5; i++)
            Settle();
        Render(main, $"f07-findfiles-ticked-{suffix}");
        find.Results.ClearSelection();
        find.Results.IsPreviewOpen = false;
        find.EditSearchCommand.Execute(null);
        find.IsEverywhere = true;
        Settle();
        Console.WriteLine($"everywhere set: {find.IsEverywhere}, chosen {find.IsChosenPlaces}, can find {find.FindCommand.CanExecute(null)}, problem {find.Problem}");
        Pump(find.FindCommand.ExecuteAsync(null));
        Console.WriteLine($"after find: everywhere {find.IsEverywhere}, places {find.Places.Count}, status {find.Status}");
        for (var i = 0; i < 20; i++)
            Settle();
        Render(main, $"f04-findfiles-everywhere-{suffix}");
    }
    return 0;

    // Async work continues on the UI thread: keep it running instead of blocking it.
    static void Pump(Task task)
    {
        for (var i = 0; i < 3000 && !task.IsCompleted; i++)
        {
            Settle();
            Thread.Sleep(5);
        }
        task.GetAwaiter().GetResult();
    }
}

if (args.Contains("--mail-review"))
{
    foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
    {
        Application.Current!.RequestedThemeVariant = theme;
        var suffix = theme == ThemeVariant.Light ? "light" : "dark";
        var demo = connector.ConnectDemo();
        var main = new MainViewModel(demo with
        {
            IsDemo = false,
            ListState = new Tenantry.Core.Lists.MemoryListStateStore(),
            Changes = new Tenantry.Core.Changes.ChangePipeline(new NoopExecutor(), new Tenantry.Core.Changes.ChangeLog(new Tenantry.Core.Cache.MemoryEntityStore()),
                new Tenantry.Core.Changes.MemoryTestModeStore(true), demo.Account),
        }, () => { });
        main.Users.LoadAsync().GetAwaiter().GetResult();
        main.Groups.LoadAsync().GetAwaiter().GetResult();
        var mail = main.MailSecurity!;
        main.SelectedSection = main.Sections.Single(s => s.Key == "mail");
        var pages = Tenantry.ViewModels.MailSecurity.MailSecurityViewModel.Pages;
        void Wait(Tenantry.ViewModels.Lists.DataListViewModel list)
        {
            for (var i = 0; i < 50 && list.IsLoading; i++)
                Settle();
            Settle();
        }

        // Quarantine: the list, each kind of message previewed, a message's page with the message shown.
        mail.SelectedPage = pages[0];
        Wait(mail.Quarantine);
        Render(main, $"m01-quarantine-{suffix}");
        foreach (var reason in mail.Quarantine.Rows.Cast<QuarantinedMessage>().Select(m => m.Reason).Distinct().Take(4).ToArray())
        {
            mail.Quarantine.PreviewRow(mail.Quarantine.Rows.Cast<QuarantinedMessage>().First(m => m.Reason == reason));
            Settle();
            Render(main, $"m02-quarantine-preview-{reason.ToLowerInvariant()}-{suffix}");
        }
        mail.OpenQuarantined(mail.Quarantine.Rows.Cast<QuarantinedMessage>().First());
        var held = (Tenantry.ViewModels.MailSecurity.QuarantinePreviewViewModel)((Tenantry.ViewModels.MailSecurity.MailRecordPageViewModel)main.SelectedTab!).Content;
        held.Look!.ShowMessageCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Settle();
        Render(main, $"m03-quarantine-page-{suffix}", height: 1200);
        main.SelectedTab = mail;

        // A release request to several people: choose who gets it, the sender checks explained.
        var allHeld = ((IMailSecurity)demo.Records!).GetQuarantineAsync(30).GetAwaiter().GetResult();
        var asked = allHeld.First(m => m.IsRequested && m.Recipients.Count > 1 && m.CanReportFalsePositive);
        mail.OpenQuarantined(asked);
        var request = (Tenantry.ViewModels.MailSecurity.QuarantinePreviewViewModel)((Tenantry.ViewModels.MailSecurity.MailRecordPageViewModel)main.SelectedTab!).Content;
        request.Look!.ShowHeadersCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        request.ReleaseCommand.Execute(null);
        request.Recipients[^1].IsTicked = false;
        Settle();
        Render(main, $"m03b-quarantine-request-{suffix}", height: 1500);
        main.Pending!.DiscardAllCommand.Execute(null);
        main.SelectedTab = mail;

        // Several ticked: the selection panel's bulk actions.
        mail.Quarantine.SelectedRows = mail.Quarantine.Rows.Take(3).ToArray();
        Settle();
        Render(main, $"m03c-quarantine-bulk-{suffix}");
        mail.Quarantine.SelectedRows = [];
        Settle();

        // Message trace: before searching, then results with a failed message previewed.
        mail.SelectedPage = pages[1];
        Settle();
        Render(main, $"m04-trace-empty-{suffix}");
        mail.SearchTraceCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Wait(mail.Trace);
        if (mail.Trace.Rows.Cast<TracedMessage>().FirstOrDefault(m => m.Status == "Failed") is { } failed)
            mail.Trace.PreviewRow(failed);
        for (var i = 0; i < 20; i++)
            Settle();
        Render(main, $"m05-trace-results-{suffix}", height: 1000);

        // Mail flow rules: the list, a rule previewed, the editor's starters, a new rule, an existing rule.
        mail.SelectedPage = pages[2];
        Wait(mail.Rules);
        Render(main, $"m06-rules-{suffix}");
        mail.Rules.PreviewRow(mail.Rules.Rows.Cast<MailFlowRule>().First());
        Settle();
        Render(main, $"m07-rule-preview-{suffix}");
        mail.NewRuleCommand.Execute(null);
        var newRule = (Tenantry.ViewModels.MailSecurity.RuleEditorViewModel)main.SelectedTab!;
        Settle();
        Render(main, $"m08-rule-starters-{suffix}", height: 1200);
        newRule.StartCommand.Execute(Tenantry.ViewModels.MailSecurity.RuleStarters.All.First(s => s.Title != "Blank"));
        Settle();
        Render(main, $"m09-rule-new-{suffix}", height: 1500);
        newRule.DiscardCommand.Execute(null);
        mail.EditRule(mail.Rules.Rows.Cast<MailFlowRule>().First());
        var existing = (Tenantry.ViewModels.MailSecurity.RuleEditorViewModel)main.SelectedTab!;
        for (var i = 0; i < 50 && existing.IsLoading; i++)
            Settle();
        existing.ShowMoreSettings = true;
        Settle();
        Render(main, $"m10-rule-existing-{suffix}", height: 1800);
        existing.DiscardCommand.Execute(null);
        main.SelectedTab = mail;

        // Reorder Rules: as it opens, then with two ticked rules moved to the top and one dragged.
        mail.ReorderRulesCommand.Execute(null);
        var order = (Tenantry.ViewModels.MailSecurity.RuleOrderViewModel)((Tenantry.ViewModels.MailSecurity.MailRecordPageViewModel)main.SelectedTab!).Content;
        Settle();
        Render(main, $"m10b-reorder-{suffix}", height: 1000);
        order.Tick(order.Rows[3], shift: false);
        order.Tick(order.Rows[4], shift: true);
        order.MoveToTopCommand.Execute(null);
        Settle();
        Render(main, $"m10c-reorder-moved-{suffix}", height: 1100);
        main.Pending!.DiscardAllCommand.Execute(null);
        main.SelectedTab = mail;

        // Trace reports: the request form (one problem shown) and the reports asked for.
        mail.SelectedPage = pages.Single(p => p.Key == "reports");
        for (var i = 0; i < 30 && !mail.Reports.IsLoaded; i++)
            Settle();
        mail.Reports.StartCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Settle();
        Render(main, $"m15-trace-reports-{suffix}", height: 1300);
        main.SelectedTab = mail;

        // Blocked senders and email authentication.
        mail.SelectedPage = pages.Single(p => p.Key == "blocked");
        for (var i = 0; i < 30 && !mail.Blocked.IsLoaded; i++)
            Settle();
        Settle();
        Render(main, $"m16-blocked-senders-{suffix}");
        mail.SelectedPage = pages.Single(p => p.Key == "domains");
        for (var i = 0; i < 30 && !mail.Domains.IsLoaded; i++)
            Settle();
        Settle();
        Render(main, $"m17-email-auth-{suffix}", height: 2400);
        main.SelectedTab = mail;

        // Reported messages: the settings, Send to Microsoft, the list with a person's report previewed.
        mail.SelectedPage = pages.Single(p => p.Key == "reported");
        for (var i = 0; i < 40 && (!mail.Reported.Routing.IsLoaded || mail.Reported.Submissions.IsLoading); i++)
            Settle();
        var reported = mail.Reported.Submissions.Rows.Cast<ThreatSubmission>().First(s => s.CanReview && !s.IsReviewed && s.ResultCategory == "notJunk");
        mail.Reported.Submissions.PreviewRow(reported);
        Settle();
        Render(main, $"m18-reported-{suffix}", height: 1100);
        main.SelectedTab = mail;

        // Threat policies: anti-spam with its default opened, quarantine policies, the connection filter.
        foreach (var (key, height) in new[] { ("tp-antispam", 2600), ("tp-safelinks", 1200), ("quarantinepolicies", 1300), ("connectionfilter", 1000), ("alerts", 2000), ("flowreports", 2600), ("presets", 1700) })
        {
            mail.SelectedPage = pages.Single(p => p.Key == key);
            for (var i = 0; i < 40; i++)
                Settle();
            if (mail.ThreatPages.GetValueOrDefault(key) is { } threat && threat.Cards.LastOrDefault() is { } card)
            {
                card.IsExpanded = true;
                Settle();
            }
            Render(main, $"m20-{key}-{suffix}", height: height);
        }
        main.SelectedTab = mail;

        // Organization settings, domains, connectors, spoofed senders and journal rules.
        foreach (var (key, height) in new[] { ("mailsettings", 2200), ("remote", 2000), ("connectors", 1100), ("accepted", 1000), ("journal", 1000), ("spoofed", 900) })
        {
            mail.SelectedPage = pages.Single(p => p.Key == key);
            for (var i = 0; i < 40; i++)
                Settle();
            if (key == "spoofed" && mail.Spoofed.Rows.Count > 0)
            {
                mail.Spoofed.PreviewRow(mail.Spoofed.Rows[0]);
                Settle();
            }
            Render(main, $"m19-{key}-{suffix}", height: height);
        }
        main.SelectedTab = mail;

        // Block and allow lists: the list, an entry previewed, the Add panel, an entry's page.
        mail.SelectedPage = pages[3];
        Wait(mail.Entries);
        Render(main, $"m11-lists-{suffix}");
        mail.Entries.PreviewRow(mail.Entries.Rows.Cast<ListEntry>().First());
        Settle();
        Render(main, $"m12-list-preview-{suffix}");
        mail.IsAddOpen = true;
        Settle();
        Render(main, $"m13-list-add-{suffix}", height: 1100);
        mail.IsAddOpen = false;
        mail.Entries.OpenRow(mail.Entries.Rows.Cast<ListEntry>().First());
        Settle();
        Render(main, $"m14-list-entry-page-{suffix}");
    }
    return 0;
}

// --groups-review: the Groups area for reviewing by eye: the list, then for each kind of group its
// preview, Manage popup and page; New Group for each kind; Add Members from CSV. Both themes.
if (args.Contains("--groups-review"))
{
    foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
    {
        Application.Current!.RequestedThemeVariant = theme;
        var suffix = theme == ThemeVariant.Light ? "light" : "dark";
        var demo = connector.ConnectDemo();
        var main = new MainViewModel(demo with
        {
            IsDemo = false,
            ListState = new Tenantry.Core.Lists.MemoryListStateStore(),
            Changes = new Tenantry.Core.Changes.ChangePipeline(new NoopExecutor(), new Tenantry.Core.Changes.ChangeLog(new Tenantry.Core.Cache.MemoryEntityStore()),
                new Tenantry.Core.Changes.MemoryTestModeStore(true), demo.Account),
        }, () => { });
        main.Users.LoadAsync().GetAwaiter().GetResult();
        main.SelectedSection = main.Sections.Single(s => s.Key == "groups");
        main.Groups.LoadAsync().GetAwaiter().GetResult();
        Settle();
        Render(main, $"g00-list-{suffix}");
        var all = main.Groups.Rows.Cast<GroupSummary>().ToArray();
        var samples = new (string Slug, GroupSummary? Group)[]
        {
            ("team", all.FirstOrDefault(g => g.IsTeam)),
            ("m365", all.FirstOrDefault(g => g.Kind == GroupKind.Microsoft365 && !g.IsTeam && !g.IsDynamic)),
            ("security", all.FirstOrDefault(g => g.Kind == GroupKind.Security && !g.IsDynamic && !g.SyncedFromOnPremises)),
            ("dynamic", all.FirstOrDefault(g => g.IsDynamic)),
            ("synced", all.FirstOrDefault(g => g.SyncedFromOnPremises)),
            ("dl", all.FirstOrDefault(g => g.Kind == GroupKind.Distribution)),
            ("mailsec", all.FirstOrDefault(g => g.Kind == GroupKind.MailEnabledSecurity)),
            ("shared", all.FirstOrDefault(g => g.Kind == GroupKind.SharedMailbox)),
            ("room", all.FirstOrDefault(g => g.Kind == GroupKind.RoomMailbox)),
        };
        var n = 0;
        foreach (var (slug, group) in samples)
        {
            n++;
            if (group is null)
            {
                Console.WriteLine($"  (no {slug} group in the demo)");
                continue;
            }
            main.SelectedSection = main.Sections.Single(s => s.Key == "groups");
            // Back to the list (the first tab): the last sample's page is still open.
            main.SelectedTab = main.Tabs[0];
            main.Groups.PreviewRow(group);
            Settle();
            Render(main, $"g{n:00}-{slug}-preview-{suffix}");
            var preview = (GroupDetailViewModel)main.Groups.PreviewModel!;
            preview.ManagePeopleCommand.Execute(null);
            Settle();
            Render(main, $"g{n:00}-{slug}-manage-{suffix}");
            main.CloseDialog();
            if (preview.HasSettings)
            {
                preview.ManageSettingsCommand.Execute(null);
                Settle();
                Render(main, $"g{n:00}-{slug}-settings-{suffix}", height: 1200);
                main.CloseDialog();
            }
            main.OpenGroup(group);
            Settle();
            var groupPage = (GroupDetailViewModel)main.SelectedTab!;
            Render(main, $"g{n:00}-{slug}-page-{suffix}", height: 1200);
            // Each of the page's other tabs it has.
            var areas = new (int Index, string Name, bool Shown)[]
            {
                (1, "settings", groupPage.HasSettings),
                (2, "mail", groupPage.Settings?.HasMail == true),
                (3, "lifecycle", groupPage.Settings?.HasLifecycle == true),
                (GroupDetailViewModel.MailboxGeneralArea, "general", groupPage.HasMailboxTabs),
                (GroupDetailViewModel.MailboxMailArea, "mailboxmail", groupPage.HasMailboxTabs),
            };
            foreach (var (index, name, shown) in areas.Where(a => a.Shown))
            {
                groupPage.SelectedArea = index;
                Settle();
                Render(main, $"g{n:00}-{slug}-page-{name}-{suffix}", height: 1200);
            }
        }
        main.SelectedSection = main.Sections.Single(s => s.Key == "groups");
        main.SelectedTab = main.Tabs[0];
        main.Groups.SecondaryAction!.Run!();
        Settle();
        Render(main, $"g19-deleted-groups-{suffix}");
        main.CloseDialog();
        // A dynamic group's rule, being changed and tested.
        if (samples.First(s => s.Slug == "security").Group is { } toRule)
        {
            main.OpenGroup(toRule);
            Settle();
            var rulePage = (GroupDetailViewModel)main.SelectedTab!;
            rulePage.SelectedArea = 1;
            var settings = rulePage.Settings!;
            settings.IsDynamicDraft = true;
            settings.RuleDraft = "(user.department -eq \"Finance\")";
            foreach (var who in main.Users.Rows.Cast<UserSummary>().Where(u => u.Department is not null).Take(2))
            {
                settings.TestPicker.Query = who.DisplayName;
                settings.TestPicker.PickCommand.Execute(settings.TestPicker.Results.First());
                Settle();
            }
            Render(main, $"g18-rule-draft-{suffix}", height: 1400);
        }
        foreach (var kind in Tenantry.ViewModels.Records.NewGroupViewModel.Kinds)
        {
            main.Groups.PrimaryAction!.Run!();
            var form = (Tenantry.ViewModels.Records.NewGroupViewModel)main.Dialog!.Content;
            form.Kind = kind;
            Settle();
            Render(main, $"g20-new-{kind.Kind.ToString().ToLowerInvariant()}-{suffix}", height: 1300);
            main.CloseDialog();
        }
        if (samples.First(s => s.Slug == "security").Group is { } forCsv)
        {
            main.OpenGroup(forCsv);
            Settle();
            ((GroupDetailViewModel)main.SelectedTab!).People.ImportMembers?.Invoke();
            Settle();
            Render(main, $"g30-import-members-{suffix}");
            main.CloseDialog();
        }

        // Contacts: a list with outside members, the Contacts page, a contact's preview and page
        // (with changes staged), New Contact from the list's "Add an Outside Address".
        if (all.FirstOrDefault(g => g.Id == Tenantry.Demo.DemoTenantDirectory.PartnersListId) is { } partners)
        {
            main.OpenGroup(partners);
            Settle();
            Render(main, $"c01-list-with-contacts-{suffix}", height: 1300);
            // Add Member, someone it can't find: the popup offers to add their address as a contact.
            var listPage = (GroupDetailViewModel)main.SelectedTab!;
            Render(main, $"c01b-add-member-outside-{suffix}", height: 1300, during: window =>
            {
                var add = window.GetVisualDescendants().OfType<Tenantry.App.Views.AddButton>().First(a => a.DataContext == listPage.People.MemberPicker);
                var open = add.GetVisualDescendants().OfType<Button>().First();
                open.Flyout!.ShowAt(open);
                Settle();
                listPage.People.MemberPicker.Query = "jamie.lee@northwind.example";
            });
            listPage.People.MemberPicker.Query = "jamie.lee@northwind.example";
            listPage.People.MemberPicker.UseOtherCommand.Execute(null);
            var form = (Tenantry.ViewModels.Records.NewContactViewModel)main.Dialog!.Content;
            form.Company = "Northwind Traders";
            Settle();
            Render(main, $"c02-new-contact-{suffix}", height: 1100);
            form.AddCommand.Execute(null);
            Settle();
            Render(main, $"c03-list-adding-contact-{suffix}", height: 1300);
        }
        main.SelectedSection = main.Sections.Single(s => s.Key == "contacts");
        main.SelectedTab = main.Tabs[0];
        main.Contacts.LoadAsync().GetAwaiter().GetResult();
        Settle();
        Render(main, $"c04-contacts-{suffix}");
        var contacts = main.Contacts.Rows.Cast<ContactSummary>().ToArray();
        main.Contacts.PreviewRow(contacts.First(c => c.Lists.Count > 0));
        Settle();
        Render(main, $"c05-contact-preview-{suffix}");
        main.OpenContact(contacts.First(c => c.Lists.Count > 0));
        Settle();
        Render(main, $"c06-contact-page-{suffix}", height: 1300);
        var contactPage = (ContactDetailViewModel)main.SelectedTab!;
        var title = contactPage.Details.SelectMany(g => g.Fields).Single(f => f.Label == "Job Title");
        title.EditCommand.Execute(null);
        title.Draft = "Senior Account Manager";
        Settle();
        Render(main, $"c06b-field-editing-{suffix}", height: 1300);
        title.StageCommand.Execute(null);
        contactPage.ShowsInAddressList = false;
        contactPage.Lists[0].RemoveCommand.Execute(null);
        Settle();
        Render(main, $"c07-contact-page-staged-{suffix}", height: 1300);
        main.OpenContact(contacts.First(c => c.SyncedFromOnPremises));
        Settle();
        Render(main, $"c08-contact-synced-{suffix}", height: 1300);
        main.SelectedSection = main.Sections.Single(s => s.Key == "contacts");
        main.SelectedTab = main.Tabs[0];
        main.Contacts.PrimaryAction!.Run!();
        Settle();
        Render(main, $"c09-new-contact-blank-{suffix}", height: 1100);
        main.CloseDialog();
    }
    return 0;
}

foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
{
    Application.Current!.RequestedThemeVariant = theme;
    var suffix = theme == ThemeVariant.Light ? "light" : "dark";
    var full = theme == ThemeVariant.Light;

    Render(new ShellViewModel(connector).CurrentPage, $"welcome-{suffix}");
    var opening = new ShellViewModel(connector);
    opening.PrepareStartup();
    Render(opening.CurrentPage, $"starting-{suffix}");
    if (full)
    {
        var welcome = (WelcomeViewModel)new ShellViewModel(connector).CurrentPage;
        welcome.AskRemoveCommand.Execute(welcome.Profiles[1]);
        Render(welcome, "welcome-confirm-remove-light");
    }

    var wizard = new SetupWizardViewModel(connector, () => { }, () => { });
    wizard.ChooseAutomaticCommand.Execute(null);
    Render(wizard, $"wizard-automatic-{suffix}");

    var main = Main();
    Render(main, $"users-{suffix}");

    // Filtered, two-level sort: pills, header arrows and priority numbers.
    var list = main.Users;
    Pick(list, UserFields.Status, hide: true, "Blocked");
    Pick(list, UserFields.Licenses, hide: false, "Microsoft 365 E5", "Microsoft 365 E3");
    list.SortByColumn(list.Columns.Single(c => c.Key == UserFields.Department));
    list.AddSortByColumn(list.Columns.Single(c => c.Key == UserFields.Status));
        foreach (var c in list.Columns.Where(c => c.IsSorted || c.Key == UserFields.Status))
            Console.WriteLine($"    {c.Key}: sort={c.Sort} priority={c.SortPriority} show={c.ShowPriority} text='{c.PriorityText}' glyph={c.SortGlyph}");
    Render(main, $"users-filtered-{suffix}");

    if (full)
    {
        list.EditFilter(list.FilterFields.Single(f => f.Key == UserFields.Licenses));
        Render(main, "panel-choice-filter-light");

        list.OpenSortPanel();
        Render(main, "panel-sort-light");

        list.OpenBuilder();
        var b = list.Builder!;
        b.MatchAny = true;
        b.Rules[0].Field = b.Rules[0].Fields.Single(f => f.Key == UserFields.LastSignIn);
        b.Rules[0].Op = b.Rules[0].Ops.Single(o => o.Key == "older");
        b.Rules[0].Value = "90";
        b.AddRule();
        b.Rules[1].Field = b.Rules[1].Fields.Single(f => f.Key == UserFields.Licenses);
        b.Rules[1].Value = "Unlicensed";
        b.AddGroup();
        Render(main, "panel-builder-light");

        list.OpenColumnsPanel();
        Render(main, "panel-columns-light");
        Render(main, "panel-columns-short-light", 1200, 620);
        // Mid-drag: the third column lifted and pulled down two rows, the others making room.
        Render(main, "panel-columns-drag-light", during: w => DragHandle(w, "ColumnsList", 2, 70));
        list.ClosePanels();
        list.AddSortByColumn(list.Columns.Single(c => c.Key == UserFields.LastSignIn));
        list.OpenSortPanel();
        Render(main, "panel-sort-drag-light", during: w => DragHandle(w, "SortList", 0, 60));
        list.ClosePanels();
    }

    var grouped = Main();
    grouped.Users.SelectedGroup = grouped.Users.GroupOptions.Single(g => g.Key == UserFields.Department);
    Render(grouped, $"users-grouped-{suffix}");

    var preview = Main();
    preview.Users.PreviewRow(preview.Users.Rows[1]);
    Render(preview, $"users-preview-{suffix}");
    if (full)
    {
        Render(preview, "users-preview-small-light", 1040, 760);
        var compact = Main();
        compact.Users.ToggleDensity();
        Render(compact, "users-compact-light");
    }

    // Switching between list tabs in one window (each list must keep its own view).
    var switching = Main();
    // Grouped rows add a hidden spacer column to the grid; rebuilding columns then crashed.
    switching.Users.SelectedGroup = switching.Users.GroupOptions.Single(g => g.Key == UserFields.Department);
    switching.SelectedSection = switching.Sections.Single(s => s.Key == "groups");
    switching.SelectedSection = switching.Sections.Single(s => s.Key == "users");
    Render(switching, $"tabs-switch-{suffix}", during: _ =>
    {
        NavSection Area(string key) => switching.Sections.Single(s => s.Key == key);
        switching.OpenUser(switching.Users.Rows.OfType<UserSummary>().First());
        Settle();
        switching.SelectedSection = Area("groups");
        Settle();
        switching.SelectedSection = Area("users");
        Settle();
        switching.Users.ResetColumnsCommand.Execute(null);
        Settle();
        switching.SelectedSection = Area("groups");
    });

    // --spacer-check: a canary for the DataGrid bug behind the 2026-10-21 crash. The first run
    // shows Columns.Clear() + Add still throws on a grouped grid (if it stops throwing, the
    // workaround in DataListView.RebuildColumns can go); the second shows our rebuild doesn't.
    if (args.Contains("--spacer-check"))
    {
        var grouped2 = Main();
        grouped2.Users.SelectedGroup = grouped2.Users.GroupOptions.Single(g => g.Key == UserFields.Department);
        Render(grouped2, "spacer-check", during: w =>
        {
            var grid = w.GetVisualDescendants().OfType<DataGrid>().First();
            var internals = typeof(DataGrid).GetProperty("ColumnsInternal", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(grid)!;
            var spacer = internals.GetType().GetProperty("RowGroupSpacerColumn", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(internals)!;
            bool Represented() => (bool)spacer.GetType().GetProperty("IsRepresented", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)!.GetValue(spacer)!;
            Console.WriteLine($"    spacer represented while grouped: {Represented()}");
            var saved = grid.Columns.ToList();
            try
            {
                grid.Columns.Clear();
                grid.Columns.Add(new DataGridTextColumn { Header = "x" });
                Console.WriteLine("    Clear + Add: no error");
            }
            catch (ArgumentOutOfRangeException)
            {
                Console.WriteLine("    Clear + Add: ArgumentOutOfRangeException (the crash)");
            }
        });

        var grouped3 = Main();
        grouped3.Users.SelectedGroup = grouped3.Users.GroupOptions.Single(g => g.Key == UserFields.Department);
        Render(grouped3, "spacer-check-fixed", during: w =>
        {
            // The view's own rebuild path, while grouped: must not throw.
            foreach (var c in grouped3.Users.Columns.Where(c => c.Key == UserFields.Created))
                c.IsVisible = true;
            grouped3.Users.ResetColumnsCommand.Execute(null);
            Console.WriteLine("    view rebuild while grouped: no error");
        });
        return 0;
    }

    // Groups: the list with its preview, and a group's record page.
    var groupsPage = Main();
    groupsPage.SelectedSection = groupsPage.Sections.Single(s => s.Key == "groups");
    groupsPage.Groups.PreviewRow(groupsPage.Groups.Rows.Cast<GroupSummary>().First(g => g.DisplayName == "Finance"));
    Render(groupsPage, $"groups-{suffix}");

    // SharePoint: sites with a team site in the preview, then OneDrives on the archived view.
    var sitesPage = Main();
    sitesPage.SelectedSection = sitesPage.Sections.Single(s => s.Key == "sharepoint");
    sitesPage.SharePoint.Sites.PreviewRow(sitesPage.SharePoint.Sites.Rows.Cast<SiteSummary>().First(s => s.IsTeam));
    Render(sitesPage, $"sites-{suffix}");
    if (full)
    {
        sitesPage.SharePoint.SelectedPage = SharePointAreaViewModel.Pages[1];
        sitesPage.SharePoint.OneDrives.ApplyView(sitesPage.SharePoint.OneDrives.Views.Single(v => v.View.Id == "archived"));
        sitesPage.SharePoint.OneDrives.PreviewRow(sitesPage.SharePoint.OneDrives.Rows[0]);
        Render(sitesPage, "onedrives-light");
    }

    // Devices: the list with a managed laptop in the preview.
    var devicesPage = Main();
    devicesPage.SelectedSection = devicesPage.Sections.Single(s => s.Key == "devices");
    devicesPage.Devices.PreviewRow(devicesPage.Devices.Rows.Cast<DeviceSummary>().First(d => d.IsManaged && d.UserName is not null && d.Platform == "Windows"));
    Render(devicesPage, $"devices-{suffix}");
    if (full)
    {
        groupsPage.OpenGroup(groupsPage.Groups.Rows.Cast<GroupSummary>().First(g => g.DisplayName == "Announcements"));
        Render(groupsPage, "group-detail-light");

        // Shared mailboxes beside the groups, and one mailbox's page (people with access).
        var mailboxes = Main();
        mailboxes.SelectedSection = mailboxes.Sections.Single(s => s.Key == "groups");
        mailboxes.Groups.ApplyView(mailboxes.Groups.Views.Single(v => v.View.Id == "shared"));
        Render(mailboxes, "groups-shared-light");
        mailboxes.OpenGroup(mailboxes.Groups.Rows.Cast<GroupSummary>().OrderByDescending(g => g.Members.Count).First());
        Render(mailboxes, "mailbox-detail-light");

        // Mailbox columns and the external-forwarding view.
        var mail = Main();
        foreach (var c in mail.Users.Columns.Where(c => c.Key is UserFields.Mailbox or UserFields.Forwarding or UserFields.ForwardingTo))
            c.IsVisible = true;
        mail.Users.ApplyView(mail.Users.Views.Single(v => v.View.Id == "forwarding-external"));
        Render(mail, "users-forwarding-light");

        // Ctrl+K with a query typed.
        var search = Main();
        search.OpenPaletteCommand.Execute(null);
        search.Palette.Query = "fin";
        Render(search, "palette-light");
    }
    else
    {
        var search = Main();
        search.OpenPaletteCommand.Execute(null);
        search.Palette.Query = "fin";
        Render(search, "palette-dark");
    }

    // Editing: Test mode on, two changes staged from the preview (one still being edited), tray open.
    if (full)
    {
        var demo = connector.ConnectDemo();
        var editing = new MainViewModel(demo with
        {
            IsDemo = false,
            ListState = new Tenantry.Core.Lists.MemoryListStateStore(),
            Changes = new Tenantry.Core.Changes.ChangePipeline(new NoopExecutor(), new Tenantry.Core.Changes.ChangeLog(new Tenantry.Core.Cache.MemoryEntityStore()),
                new Tenantry.Core.Changes.MemoryTestModeStore(true), demo.Account),
        }, () => { });
        editing.Users.LoadAsync().GetAwaiter().GetResult();
        editing.Users.PreviewRow(editing.Users.Rows[1]);
        var person = (UserDetailViewModel)editing.Users.PreviewModel!;
        // The preview: summary, health, quick actions and a Manage row per area.
        Render(editing, "preview-manage-light");
        // The same preview while it's being checked against Microsoft 365.
        person.Freshness.Start();
        Render(editing, "preview-checking-light");
        person.Freshness.UpToDate(DateTimeOffset.Now);

        // Manage → Account opens the tab in a popup; one change staged, another being typed.
        person.ManageCommand.Execute(person.Account);
        person.Account.LoadAsync().GetAwaiter().GetResult();
        var fields = person.Account.Groups.SelectMany(g => g.Fields).ToDictionary(f => f.Property);
        fields["department"].EditCommand.Execute(null);
        fields["department"].Draft = "Operations";
        fields["department"].StageCommand.Execute(null);
        person.ToggleSignInCommand.Execute(null);
        fields["jobTitle"].EditCommand.Execute(null);
        fields["jobTitle"].Draft = "Senior Planner";
        Render(editing, "editing-light");

        // The record page on its Account tab, and a temporary password shown once after a reset.
        editing.CloseDialog();
        editing.OpenUser((UserSummary)editing.Users.Rows[2]);
        var page = (UserDetailViewModel)editing.SelectedTab!;
        page.SelectedSection = page.Account;
        page.Account.LoadAsync().GetAwaiter().GetResult();
        editing.Pending!.DiscardAllCommand.Execute(null);
        Render(editing, "user-account-light");

        // A check that found changes made elsewhere: the line names them, the values are briefly tinted.
        page.SelectedSection = page.Sections[0];
        Render(editing, "user-fresh-light", during: _ => page.Freshness.Updated(
            [new Tenantry.ViewModels.Records.FieldChange("status", "Status"), new Tenantry.ViewModels.Records.FieldChange("license", "Licenses")], DateTimeOffset.Now));
        page.Freshness.UpToDate(DateTimeOffset.Now);

        // Licenses & apps: a license opened to its apps, one switched off, another being added.
        page.SelectedSection = page.LicensesTab;
        page.LicensesTab.LoadAsync().GetAwaiter().GetResult();
        page.LicensesTab.Licenses[0].IsExpanded = true;
        page.LicensesTab.Licenses[0].Apps.Last().IsOn = false;
        page.LicensesTab.Licenses[0].IsExpanded = true;
        page.LicensesTab.SelectedToAdd = page.LicensesTab.AddOptions.First(o => o.IsAvailable);
        page.LicensesTab.AddLicenseCommand.Execute(null);
        page.LicensesTab.Licenses[0].IsExpanded = true;
        Render(editing, "user-licenses-light");
        editing.Pending.DiscardAllCommand.Execute(null);

        // Mail: storage, addresses (one being added), forwarding outside typed, a scheduled reply.
        page.SelectedSection = page.MailTab;
        page.MailTab.LoadAsync().GetAwaiter().GetResult();
        page.MailTab.NewAliasName = "abigayle.a";
        page.MailTab.AddAliasCommand.Execute(null);
        page.MailTab.ForwardOn = true;
        page.MailTab.ForwardTo = "abigayle@gmail.example";
        page.MailTab.ReplyScheduled = true;
        page.MailTab.InternalMessage = "I'm away until Monday. For anything urgent, contact the front desk.";
        Render(editing, "user-mail-light", height: 1400);
        editing.Pending.DiscardAllCommand.Execute(null);

        // Mail settings: limits changed, POP being turned off.
        page.MailTab.SelectedPage = Tenantry.ViewModels.Records.MailPage.Limits;
        page.MailTab.MaxSendDraft = "25";
        page.MailTab.AppRows.Single(r => r.Name == "POP").IsOn = !page.MailTab.AppRows.Single(r => r.Name == "POP").IsOn;
        Render(editing, "user-mail-settings-light", height: 1600);
        editing.Pending.DiscardAllCommand.Execute(null);

        // Archive & holds, Rules & sharing (a rule being turned off), devices (a wipe waiting for its typed name), recovery & trace.
        page.MailTab.SelectedPage = Tenantry.ViewModels.Records.MailPage.Retention;
        Render(editing, "user-mail-retention-light", height: 1100);
        page.MailTab.SelectedPage = Tenantry.ViewModels.Records.MailPage.RulesAndSharing;
        Settle();
        if (page.MailTab.Rules.Count > 0)
            page.MailTab.Rules[0].IsEnabled = false;
        Render(editing, "user-mail-rules-light", height: 1300);
        editing.Pending.DiscardAllCommand.Execute(null);
        page.MailTab.SelectedPage = Tenantry.ViewModels.Records.MailPage.Devices;
        Settle();
        page.MailTab.Devices[0].WipeCommand.Execute(null);
        editing.Pending.ApplyCommand.Execute(null);
        Render(editing, "user-mail-devices-light", height: 1000);
        editing.Pending.CancelConfirmCommand.Execute(null);
        editing.Pending.DiscardAllCommand.Execute(null);
        page.MailTab.SelectedPage = Tenantry.ViewModels.Records.MailPage.Recovery;
        Settle();
        if (page.MailTab.Trace.Count > 0)
            page.MailTab.Trace[0].IsExpanded = true;
        Render(editing, "user-mail-recovery-light", height: 1500);
        page.MailTab.SelectedPage = Tenantry.ViewModels.Records.MailPage.Delivery;

        // Converting to a shared mailbox: the options popup.
        page.OpenConvertMailboxCommand.Execute(null);
        Settle();
        Render(editing, "user-convert-light", height: 900);
        editing.CloseDialog();

        // Security & sign-in: each page.
        var security = page.Sections.OfType<Tenantry.ViewModels.Records.SecuritySection>().Single();
        page.SelectedSection = security;
        security.LoadAsync().GetAwaiter().GetResult();
        foreach (var (securityPage, name) in new[]
                 {
                     (Tenantry.ViewModels.Records.SecurityPage.Methods, "user-security-methods-light"),
                     (Tenantry.ViewModels.Records.SecurityPage.SignIns, "user-security-signins-light"),
                     (Tenantry.ViewModels.Records.SecurityPage.Access, "user-security-access-light"),
                     (Tenantry.ViewModels.Records.SecurityPage.ConditionalAccess, "user-security-policies-light"),
                 })
        {
            security.SelectedPage = securityPage;
            Settle();
            Render(editing, name, height: 1200);
        }
        security.SelectedPage = Tenantry.ViewModels.Records.SecurityPage.Methods;
        Settle();

        // Sign-in methods: changing the phone, adding a hardware token, then the Authenticator guide.
        // Drawn once first: showing the page reads its methods again, which would drop an open form.
        Render(editing, "user-security-phone-change-light", height: 1200);
        var phoneRow = security.Methods.First(m => m.Kind == "Phone");
        phoneRow.ChangeCommand.Execute(null);
        ((Tenantry.ViewModels.Records.ContactMethodForm)phoneRow.Form!).Value = "+1 555 0100 222";
        Settle();
        Render(editing, "user-security-phone-change-light", height: 1200);
        ((Tenantry.ViewModels.Records.ContactMethodForm)phoneRow.Form!).CancelCommand.Execute(null);
        security.AddHardwareTokenCommand.Execute(null);
        Settle();
        Render(editing, "user-security-token-light", height: 1300);
        ((Tenantry.ViewModels.Records.HardwareTokenForm)security.Form!).CancelCommand.Execute(null);
        // Demo people aren't test-marked: Test mode off (by typing the name) so the pass is made, then on again.
        editing.Pending.StartTurnOffCommand.Execute(null);
        editing.Pending.TurnOffText = editing.TenantName;
        editing.Pending.TurnOffTestModeCommand.Execute(null);
        security.SetUpAuthenticatorCommand.Execute(null);
        Settle();
        Render(editing, "user-security-authenticator-start-light", height: 900);
        var guide = (Tenantry.ViewModels.Records.AuthenticatorSetupViewModel)editing.Dialog!.Content;
        guide.CreatePassCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Settle();
        if (guide.HasProblem)
            Console.WriteLine($"guide: {guide.Problem} (test mode {editing.Pending.IsTestMode})");
        Render(editing, "user-security-authenticator-light", height: 900);
        editing.CloseDialog();
        editing.Pending.TurnOnTestModeCommand.Execute(null);

        // Devices: the laptop opened to its keys and actions, then its (made-up) recovery key shown.
        var devices = page.Sections.OfType<Tenantry.ViewModels.Records.DevicesSection>().Single();
        page.SelectedSection = devices;
        devices.LoadAsync().GetAwaiter().GetResult();
        devices.Devices[0].IsExpanded = true;
        Settle();
        Render(editing, "user-devices-light", height: 1100);
        Tenantry.ViewModels.Records.SecretRow.ShowFor = TimeSpan.FromHours(1);
        _ = devices.Devices[0].Secrets[0].ShowCommand.ExecuteAsync(null);
        Settle();
        Render(editing, "user-devices-key-light", height: 1100);
        // Microsoft 365 Apps: activations and where they signed in, below the devices.
        devices.Devices[0].IsExpanded = false;
        Settle();
        Render(editing, "user-devices-apps-light", height: 1700);

        // OneDrive: storage and who has access, with a colleague being given access.
        var oneDrive = page.Sections.OfType<Tenantry.ViewModels.Records.OneDriveSection>().Single();
        page.SelectedSection = oneDrive;
        oneDrive.LoadAsync().GetAwaiter().GetResult();
        oneDrive.AccessPicker.Query = "a";
        if (oneDrive.AccessPicker.Results.FirstOrDefault() is { } colleague)
            oneDrive.AccessPicker.PickCommand.Execute(colleague);
        Settle();
        Render(editing, "user-onedrive-light", height: 1000);
        editing.Pending.DiscardAllCommand.Execute(null);

        // Offboarding: the checklist popup.
        page.OffboardCommand.Execute(null);
        Settle();
        Render(editing, "user-offboard-light", height: 1700);
        editing.CloseDialog();

        // Compromised account: warning signs found, with their fixes, and the response.
        // A demo person with warning signs, so the findings show.
        foreach (var candidate in editing.Users.Rows.Cast<UserSummary>().Take(25))
        {
            editing.RespondToCompromise([candidate]);
            var response = (Tenantry.ViewModels.Workflows.CompromiseViewModel)editing.Dialog!.Content;
            for (var i = 0; i < 50 && response.IsChecking; i++)
                Settle();
            if (response.Findings.Count > 0)
            {
                // Their own page behind the popup, as when it's opened from it.
                var dialog = editing.Dialog;
                editing.OpenUser(candidate);
                editing.ShowDialog(dialog!);
                Settle();
                break;
            }
            editing.CloseDialog();
        }
        Settle();
        Render(editing, "user-compromise-light", height: 1300);
        editing.CloseDialog();

        // Activity: last active per app, Tenantry's changes, Microsoft's audit log.
        var activity = page.Sections.OfType<Tenantry.ViewModels.Records.ActivitySection>().Single();
        page.SelectedSection = activity;
        activity.LoadAsync().GetAwaiter().GetResult();
        Settle();
        Render(editing, "user-activity-light", height: 1300);

        // Mail & security: quarantine with a phishing message previewed and being released; then a message trace.
        if (editing.MailSecurity is { } mailArea)
        {
            editing.SelectedSection = editing.Sections.Single(s => s.Key == "mail");
            for (var i = 0; i < 50 && mailArea.Quarantine.IsLoading; i++)
                Settle();
            var held = mailArea.Quarantine.Rows.Cast<QuarantinedMessage>().First(m => m.Reason == "Phish" && !m.IsReleased);
            mailArea.Quarantine.PreviewRow(held);
            var heldPreview = (Tenantry.ViewModels.MailSecurity.QuarantinePreviewViewModel)mailArea.Quarantine.PreviewModel!;
            heldPreview.Look!.ShowMessageCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            heldPreview.AllowSender = true;
            heldPreview.ReleaseCommand.Execute(null);
            Settle();
            Render(editing, "mail-quarantine-light", height: 1000);
            editing.Pending.DiscardAllCommand.Execute(null);
            // A quarantined message as its own page, with the message shown.
            mailArea.OpenQuarantined(mailArea.Quarantine.Rows.Cast<QuarantinedMessage>().First(m => m.Reason == "Malware"));
            var heldPage = (Tenantry.ViewModels.MailSecurity.QuarantinePreviewViewModel)((Tenantry.ViewModels.MailSecurity.MailRecordPageViewModel)editing.SelectedTab!).Content;
            heldPage.Look!.ShowMessageCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            Settle();
            Render(editing, "mail-quarantine-page-light", height: 1000);
            editing.SelectedTab = mailArea;
            mailArea.SelectedPage = Tenantry.ViewModels.MailSecurity.MailSecurityViewModel.Pages[1];
            // Before searching, then mid-search (the wheel), then the results.
            Settle();
            Render(editing, "mail-trace-empty-light", height: 900);
            mailArea.Trace.ShowLoading("Searching message trace… This can take up to a minute for a busy day.");
            Settle();
            Render(editing, "mail-trace-searching-light", height: 900);
            mailArea.Trace.ShowLoading(null);
            mailArea.SearchTraceCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            mailArea.Trace.PreviewRow(mailArea.Trace.Rows.Cast<TracedMessage>().First(m => m.Status == "Failed"));
            for (var i = 0; i < 20; i++)
                Settle();
            Render(editing, "mail-trace-light", height: 1000);

            // Mail flow rules: a rule in Test mode previewed, being moved up.
            mailArea.SelectedPage = Tenantry.ViewModels.MailSecurity.MailSecurityViewModel.Pages[2];
            for (var i = 0; i < 50 && mailArea.Rules.IsLoading; i++)
                Settle();
            mailArea.Rules.PreviewRow(mailArea.Rules.Rows.Cast<MailFlowRule>().First(r => r.Mode == RuleMode.Test));
            ((Tenantry.ViewModels.MailSecurity.RulePreviewViewModel)mailArea.Rules.PreviewModel!).MoveUpCommand.Execute(null);
            Settle();
            Render(editing, "mail-rules-light", height: 1000);
            editing.Pending.DiscardAllCommand.Execute(null);

            // The rule editor: the starters, a starter with blanks still to fill and the action list open, then an existing rule.
            mailArea.NewRuleCommand.Execute(null);
            var newRule = (Tenantry.ViewModels.MailSecurity.RuleEditorViewModel)editing.SelectedTab!;
            Settle();
            Render(editing, "rule-editor-starters-light", height: 1000);
            newRule.StartCommand.Execute(Tenantry.ViewModels.MailSecurity.RuleStarters.All.Single(s => s.Title == "Copy Mail to Someone"));
            newRule.Conditions[0].Main!.NewEntry = "pat@northgate.example, sam@northgate.example";
            Settle();
            Render(editing, "rule-editor-new-light", height: 1500);
            // The add-an-action dropdown, searched.
            newRule.ActionPicker.Search = "recipients";
            Render(editing, "rule-editor-picker-light", height: 1500, during: w =>
            {
                var add = w.GetVisualDescendants().OfType<Avalonia.Controls.Button>().First(b => b.Name == "AddAction");
                add.BringIntoView();
                Settle();
                add.Flyout!.ShowAt(add);
            });
            newRule.DiscardCommand.Execute(null);
            mailArea.EditRule(mailArea.Rules.Rows.Cast<MailFlowRule>().First());
            var existing = (Tenantry.ViewModels.MailSecurity.RuleEditorViewModel)editing.SelectedTab!;
            for (var i = 0; i < 50 && existing.IsLoading; i++)
                Settle();
            existing.ShowMoreSettings = true;
            existing.Exceptions[0].Main!.NewEntry = "accounts@northgate.example";
            existing.Exceptions[0].Main!.AddEntry();
            existing.Conditions[0].Main!.SelectedChoice = existing.Conditions[0].Main!.Choices.First(c => c.Value == "InOrganization");
            Settle();
            Render(editing, "rule-editor-edit-light", height: 1900);
            existing.DiscardCommand.Execute(null);

            // Block and allow lists: the Add panel with a bad line, and an entry previewed.
            mailArea.SelectedPage = Tenantry.ViewModels.MailSecurity.MailSecurityViewModel.Pages[3];
            for (var i = 0; i < 50 && mailArea.Entries.IsLoading; i++)
                Settle();
            mailArea.IsAddOpen = true;
            mailArea.AddEntries.Values = "phish@lookalike.example\nnot valid";
            mailArea.AddEntries.Notes = "Reported by the front desk";
            mailArea.AddEntries.StageCommand.Execute(null);
            mailArea.Entries.PreviewRow(mailArea.Entries.Rows.Cast<ListEntry>().First(e => !e.Block));
            Settle();
            Render(editing, "mail-lists-light", height: 1200);
            editing.Pending.DiscardAllCommand.Execute(null);

            // Email authentication: one row a domain, a domain's checks in the preview.
            mailArea.SelectedPage = Tenantry.ViewModels.MailSecurity.MailSecurityViewModel.Pages.Single(p => p.Key == "domains");
            for (var i = 0; i < 30 && !mailArea.Domains.IsLoaded; i++)
                Settle();
            mailArea.Domains.List.ApplyView(mailArea.Domains.List.Views.Single(v => v.View.Id == "all"));
            mailArea.Domains.List.PreviewRow(mailArea.Domains.List.Rows.Cast<MailDomain>().First(d => d.Worst == CheckState.Problem));
            Settle();
            Render(editing, "mail-domains-light", height: 1000);
            // Connectors: one row each, a connector's switch and Delete in the preview.
            mailArea.SelectedPage = Tenantry.ViewModels.MailSecurity.MailSecurityViewModel.Pages.Single(p => p.Key == "connectors");
            for (var i = 0; i < 30 && !mailArea.Connectors.IsLoaded; i++)
                Settle();
            mailArea.Connectors.List.PreviewRow(mailArea.Connectors.List.Rows.Cast<MailConnector>().First());
            Settle();
            Render(editing, "mail-connectors-light", height: 900);
            editing.SelectedSection = editing.Sections[0];
        }

        // Groups & access: their groups (one membership being removed), a group being searched for.
        editing.Groups.LoadAsync().GetAwaiter().GetResult();
        page.Update(page.User);
        page.SelectedSection = page.GroupsTab;
        page.GroupsTab.LoadAsync().GetAwaiter().GetResult();
        if (page.GroupsTab.Groups.FirstOrDefault() is { } firstGroup)
            firstGroup.Toggles[0].IsOn = false;
        Render(editing, "user-groups-light");
        editing.Pending.DiscardAllCommand.Execute(null);

        // A group's preview → Manage: owners and members in a popup, one owner being removed, the members searched.
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "groups");
        editing.Groups.PreviewRow(editing.Groups.Rows.Cast<GroupSummary>().First(g => g.DisplayName == "Finance"));
        Render(editing, "group-preview-manage-light");
        var finance = (GroupDetailViewModel)editing.Groups.PreviewModel!;
        finance.ManagePeopleCommand.Execute(null);
        finance.People.Owners[0].RemoveCommand.Execute(null);
        finance.People.MemberFilter = "a";
        Render(editing, "group-people-light");
        finance.People.MemberFilter = "";
        editing.CloseDialog();
        editing.Pending.DiscardAllCommand.Execute(null);

        // A shared mailbox's people with access, one right being added.
        editing.Groups.ApplyView(editing.Groups.Views.Single(v => v.View.Id == "shared"));
        editing.Groups.PreviewRow(editing.Groups.Rows.Cast<GroupSummary>().OrderByDescending(g => g.Members.Count).First());
        var mailbox = (GroupDetailViewModel)editing.Groups.PreviewModel!;
        mailbox.ManagePeopleCommand.Execute(null);
        mailbox.People.Access[0].Toggles[2].IsOn = !mailbox.People.Access[0].Toggles[2].IsOn;
        Render(editing, "mailbox-people-light");
        editing.CloseDialog();
        editing.Pending.DiscardAllCommand.Execute(null);
        // Shift-click range on the checkboxes: click row 2, Shift-click row 6 → rows 2 to 6.
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "users");
        editing.Users.ClearSelectionCommand.Execute(null);
        Render(editing, "users-range-light", during: w =>
        {
            ClickCheck(w, 1, shift: false);
            ClickCheck(w, 5, shift: true);
        });
        var shownRows = editing.Users.Rows.ToList();
        var range = editing.Users.SelectedRows.Select(r => shownRows.IndexOf(r)).Order().ToArray();
        Console.WriteLine($"    shift-click range checked rows: {string.Join(",", range)}");
        if (!range.SequenceEqual([1, 2, 3, 4, 5]))
            throw new InvalidOperationException("Shift-click range didn't check rows 1 to 5");
        editing.Users.SelectedRows = [];

        // Bulk edit: three users checked turn the preview into the selection panel.
        editing.Users.SelectedRows = editing.Users.Rows.Skip(3).Take(3).ToArray();
        Render(editing, "users-selected-light");
        // A detail staged for all of them, and an action opened in place.
        var panel = (Tenantry.ViewModels.Records.SelectionPanelViewModel)editing.Users.PreviewModel!;
        var department = panel.Details!.Fields.Single(f => f.Property == "department");
        department.EditCommand.Execute(null);
        department.Draft = "Operations";
        department.StageCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        panel.Bulk!.ToggleCommand.Execute(panel.Bulk.Actions.Single(a => a.Title == "Add to a Group"));
        panel.Bulk.Actions.Single(a => a.Title == "Add to a Group").Picker!.Query = "sg";
        Render(editing, "bulk-edit-light");
        editing.Pending.DiscardAllCommand.Execute(null);
        editing.Users.ClearSelectionCommand.Execute(null);

        // The same panel for groups and mailboxes.
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "groups");
        editing.Groups.ApplyView(editing.Groups.Views.First());
        editing.Groups.SelectedRows = editing.Groups.Rows.Take(4).ToArray();
        Render(editing, "groups-selected-light");
        editing.Groups.ClearSelectionCommand.Execute(null);

        // Devices: several selected, with Delete Stale Devices open.
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "devices");
        editing.Devices.LoadAsync().GetAwaiter().GetResult();
        editing.Devices.SelectedRows = editing.Devices.Rows.Take(5).ToArray();
        var devicePanel = (Tenantry.ViewModels.Records.SelectionPanelViewModel)editing.Devices.PreviewModel!;
        devicePanel.Bulk!.ToggleCommand.Execute(devicePanel.Bulk.Actions.Single(a => a.Title == "Delete Stale Devices"));
        Render(editing, "devices-selected-light");
        editing.Devices.ClearSelectionCommand.Execute(null);

        // A device's page, every tab: a Windows laptop that fails a policy.
        var failing = editing.Devices.Rows.Cast<DeviceSummary>().First(d => d.Platform == "Windows" && d.IsManaged && d.Compliant == false && d.UserId is not null);
        editing.OpenDevice(failing);
        var devicePage = (DeviceDetailViewModel)editing.SelectedTab!;
        foreach (var section in devicePage.Sections)
        {
            devicePage.SelectedSection = section;
            for (var i = 0; i < 20; i++)
                Settle();
            Render(editing, $"device-{section.Key}-light", height: section.Key is "apps" or "overview" ? 1300 : 900);
        }
        devicePage.SelectedSection = devicePage.Sections[0];
        // The page's actions, grouped, with Fresh Start open.
        var freshStart = devicePage.Overview.Actions!.Actions.Single(a => a.Title == "Fresh Start");
        devicePage.Overview.Actions.ToggleCommand.Execute(freshStart);
        Render(editing, "device-actions-light", height: 1500);
        devicePage.Overview.Actions.ToggleCommand.Execute(freshStart);

        // Autopilot, with a device in the preview.
        editing.SelectedTab = editing.DevicesArea;
        editing.DevicesArea.SelectedPage = DevicesAreaViewModel.Pages.Single(p => p.Key == "autopilot");
        for (var i = 0; i < 20; i++)
            Settle();
        editing.DevicesArea.Autopilot.PreviewRow(editing.DevicesArea.Autopilot.Rows[0]);
        Render(editing, "autopilot-light");
        // Compliance policies, the Windows one opened.
        editing.DevicesArea.SelectedPage = DevicesAreaViewModel.Pages.Single(p => p.Key == "compliance");
        for (var i = 0; i < 20 && !editing.DevicesArea.Compliance.IsLoaded; i++)
            Settle();
        editing.DevicesArea.Compliance.Cards.First(c => c.Name == "Windows Baseline").IsExpanded = true;
        for (var i = 0; i < 5; i++)
            Settle();
        Render(editing, "compliance-light", height: 3200);
        // Configuration profiles: BitLocker (a choice with an inner setting) and the printers (a repeating group) opened.
        editing.DevicesArea.SelectedPage = DevicesAreaViewModel.Pages.Single(p => p.Key == "configuration");
        for (var i = 0; i < 20 && !editing.DevicesArea.Configuration.IsLoaded; i++)
            Settle();
        foreach (var name in new[] { "BitLocker for Windows", "Office Printers" })
            editing.DevicesArea.Configuration.Cards.First(c => c.Name == name).IsExpanded = true;
        for (var i = 0; i < 20; i++)
            Settle();
        Render(editing, "configuration-light", height: 2800);
        // Purview protection: a label, a DLP policy with its rules, the file plan.
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "security");
        Settle();
        foreach (var (key, open, height) in new[] { ("labels", "Confidential", 2400), ("dlp", "U.S. Financial Data", 3200), ("fileplan", "", 2200) })
        {
            editing.SecurityArea!.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == key);
            var kinds = editing.SecurityArea.PurviewPages[key].Kinds;
            for (var i = 0; i < 20 && !kinds.All(k => k.IsLoaded); i++)
                Settle();
            if (open.Length > 0)
                kinds[0].Cards.First(c => c.Name == open).IsExpanded = true;
            for (var i = 0; i < 20; i++)
                Settle();
            Render(editing, $"purview-{key}-light", height: height);
        }
        // Health (15a): service health with an issue open, Message Center with a post open.
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "health");
        Settle();
        foreach (var (key, orgList) in new[] { ("servicehealth", editing.Health.Health.Issues), ("messagecenter", editing.Health.Messages.Posts) })
        {
            editing.Health.SelectedPage = HealthAreaViewModel.Pages.Single(p => p.Key == key);
            for (var i = 0; i < 30 && orgList.Rows.Count == 0; i++)
                Settle();
            orgList.PreviewRow(orgList.Rows[0]);
            for (var i = 0; i < 20; i++)
                Settle();
            Render(editing, $"org-{key}-light", height: 1100);
        }
        // A view's count growing after the chips are laid out (2 → 100) must widen its chip, not spill past its edge.
        editing.Health.SelectedPage = HealthAreaViewModel.Pages.Single(p => p.Key == "servicehealth");
        Render(editing, "org-servicehealth-count-grows-light", height: 700, during: w =>
        {
            var chip = editing.Health.Health.Issues.ChipViews.Single(v => v.Name == "Resolved");
            var was = chip.Count;
            // Also while hidden: the count changes on another page, then the page shows again.
            editing.Health.SelectedPage = HealthAreaViewModel.Pages.Single(p => p.Key == "messagecenter");
            Settle();
            chip.Count = 1000;
            Settle();
            editing.Health.SelectedPage = HealthAreaViewModel.Pages.Single(p => p.Key == "servicehealth");
            Settle();
            var button = w.GetVisualDescendants().OfType<Button>().First(b => b.DataContext == chip && b.IsEffectivelyVisible);
            var inner = button.GetVisualDescendants().OfType<StackPanel>().First();
            Console.WriteLine($"    count chip: button {button.Bounds.Width:F1} wide, content {inner.Bounds.Width:F1} + padding {button.Padding.Left + button.Padding.Right}" +
                $" ({(button.Bounds.Width + 0.5 >= inner.DesiredSize.Width + button.Padding.Left + button.Padding.Right + 2 ? "fits" : "SPILLS")}; was {was})");
        });
        // Organization (15b-15f): card pages, a domain and a team opened, and a usage report.
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "organization");
        Settle();
        foreach (var (key, open, height) in new[] { ("licenses", "", 1100), ("usersettings", "", 2400), ("domains", "zz-tenantry-test.example", 1900), ("teams", "Operations", 2600),
                     ("teamsmeetings", "Front Desk", 2200), ("crosstenant", "", 2200), ("usage", "", 1000) })
        {
            editing.Organization.SelectedPage = OrganizationAreaViewModel.Pages.Single(p => p.Key == key);
            if (editing.Organization.OrgPages.GetValueOrDefault(key) is { } orgPage)
            {
                for (var i = 0; i < 30 && !orgPage.Kinds.All(k => k.IsLoaded); i++)
                    Settle();
                if (open.Length > 0)
                    orgPage.Kinds[0].Cards.First(c => c.Name == open).IsExpanded = true;
            }
            for (var i = 0; i < 30; i++)
                Settle();
            Render(editing, $"org-{key}-light", height: height);
        }
        // The generic Intune pages: apps (Company Portal opened), update rings, enrollment settings, a remediation.
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "devices");
        editing.SelectedTab = editing.Tabs[0];
        Settle();
        foreach (var (key, open, height) in new[] { ("apps", "Company Portal", 1900), ("rings", "Pilot Ring", 2200), ("enrollment", "Staff Device Limit", 1500), ("remediations", "Clear Old Temp Files", 1700), ("mam-ios", "iPhone Work Data", 2600) })
        {
            editing.DevicesArea.SelectedPage = DevicesAreaViewModel.Pages.Single(p => p.Key == key);
            var objects = editing.DevicesArea.ObjectPages[key];
            for (var i = 0; i < 20 && !objects.IsLoaded; i++)
                Settle();
            objects.Cards.First(c => c.Name == open).IsExpanded = true;
            for (var i = 0; i < 20; i++)
                Settle();
            Render(editing, $"intune-{key}-light", height: height);
        }
        editing.DevicesArea.SelectedPage = DevicesAreaViewModel.Pages[0];

        // A site's page, every tab: a team site that's shared outside the organization (opened from SharePoint, as in the app).
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "sharepoint");
        editing.SharePoint.Sites.LoadAsync().GetAwaiter().GetResult();
        editing.OpenSite(editing.SharePoint.Sites.Rows.Cast<SiteSummary>().Where(s => s.GroupId is not null).OrderByDescending(s => s.Sharing).ThenByDescending(s => s.IsTeam).First());
        var sitePage = (SiteDetailViewModel)editing.SelectedTab!;
        foreach (var section in sitePage.Sections)
        {
            sitePage.SelectedSection = section;
            for (var i = 0; i < 20; i++)
                Settle();
            if (section is Tenantry.ViewModels.Records.SiteLibrariesSection libraries && libraries.Libraries.Count > 0)
            {
                libraries.Libraries[0].IsExpanded = true;
                for (var i = 0; i < 10; i++)
                    Settle();
            }
            Render(editing, $"site-{section.Key}-light", height: 1000);
        }

        // Site actions (7c): Lock open on the Overview, a member being removed and someone being added, the no-access note with its button.
        sitePage.SelectedSection = sitePage.Sections[0];
        sitePage.Actions!.Selected = sitePage.Actions.Actions.Single(a => a.Title == "Lock");
        for (var i = 0; i < 10; i++)
            Settle();
        Render(editing, "site-actions-light", height: 1100);
        sitePage.Actions.Selected = null;
        var sitePermissions = sitePage.Sections.OfType<Tenantry.ViewModels.Records.SitePermissionsSection>().Single();
        sitePage.SelectedSection = sitePermissions;
        Settle();
        sitePermissions.Groups.Single(g => g.Name == "Members").Members.First(m => m.ActionText == "Remove").DoCommand.Execute(null);
        var visitorsCard = sitePermissions.Groups.Single(g => g.Name == "Visitors");
        visitorsCard.Picker!.Query = editing.Users.Rows.Cast<UserSummary>().First(u => u.Kind == UserKind.Member).DisplayName;
        visitorsCard.Picker.PickCommand.Execute(visitorsCard.Picker.Results.First());
        for (var i = 0; i < 10; i++)
            Settle();
        Render(editing, "site-permissions-editing-light", height: 1300);
        editing.Pending!.DiscardAllCommand.Execute(null);
        editing.OpenSite(editing.SharePoint.Sites.Rows.Cast<SiteSummary>().First(s => s.OwnerName is null && s.Kind == SiteKind.TeamSite && !s.IsArchived));
        var noAccess = (SiteDetailViewModel)editing.SelectedTab!;
        noAccess.SelectedSection = noAccess.Sections.OfType<Tenantry.ViewModels.Records.SitePermissionsSection>().Single();
        for (var i = 0; i < 10; i++)
            Settle();
        Render(editing, "site-noaccess-light", height: 700);

        // New Site and Deleted Sites.
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "sharepoint");
        editing.SharePoint.Sites.RunPrimaryActionCommand.Execute(null);
        var newSite = (Tenantry.ViewModels.Records.NewSiteViewModel)editing.Dialog!.Content;
        newSite.Name = "Project Hub";
        Settle();
        Render(editing, "new-site-light", height: 1100);
        editing.CloseDialogCommand.Execute(null);
        editing.SelectedTab = editing.Tabs[0];
        editing.SharePoint.SelectedPage = SharePointAreaViewModel.Pages.Single(p => p.Key == "deleted");
        for (var i = 0; i < 20; i++)
            Settle();
        editing.SharePoint.Deleted.PreviewRow(editing.SharePoint.Deleted.Rows[0]);
        Render(editing, "deleted-sites-light");
        editing.SharePoint.SelectedPage = SharePointAreaViewModel.Pages[0];

        // Security & Compliance (8a): Admin Roles with a role in the preview, a role's page (both tabs), the custom-role editor.
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "security");
        editing.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "roles");
        for (var i = 0; i < 20; i++)
            Settle();
        var userAdmin = editing.SecurityArea.Roles.Rows.Cast<RoleSummary>().First(r => r.Role.Name == "User Administrator");
        editing.SecurityArea.Roles.PreviewRow(userAdmin);
        Render(editing, "roles-light");
        editing.OpenRole(userAdmin);
        var rolePage = (RoleDetailViewModel)editing.SelectedTab!;
        Settle();
        Render(editing, "role-assignments-light", height: 1100);
        rolePage.SelectedSection = rolePage.Sections[1];
        Settle();
        Render(editing, "role-permissions-light");
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "security");
        editing.SecurityArea.Roles.RunPrimaryActionCommand.Execute(null);
        var roleEditor = (Tenantry.ViewModels.Records.CustomRoleEditorViewModel)editing.Dialog!.Content;
        for (var i = 0; i < 20 && roleEditor.IsLoading; i++)
            Settle();
        roleEditor.Name = "Password Reset Desk";
        roleEditor.Template = roleEditor.StartFrom.First(r => r.Name == "Helpdesk Administrator");
        Settle();
        Render(editing, "custom-role-light", height: 1200);
        editing.CloseDialogCommand.Execute(null);

        // PIM (8a-2), from the demo acting as a tenant with Entra ID P2: My Roles with a form open, Approvals, a role's Settings tab.
        var premium = new MainViewModel(new TenantConnector().ConnectDemo(premium: true) with { ListState = new Tenantry.Core.Lists.MemoryListStateStore() }, () => { });
        premium.InitializeAsync().GetAwaiter().GetResult();
        premium.SelectedSection = premium.Sections.Single(s => s.Key == "security");
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "myroles");
        for (var i = 0; i < 20; i++)
            Settle();
        premium.SecurityArea.MyRoles.Eligible[0].OpenCommand.Execute(null);
        premium.SecurityArea.MyRoles.Eligible[0].Justification = "Reviewing last week's sign-in alerts";
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "pim-myroles-light");
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "approvals");
        for (var i = 0; i < 20; i++)
            Settle();
        Render(premium, "pim-approvals-light");
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "roles");
        for (var i = 0; i < 20; i++)
            Settle();
        premium.OpenRole(premium.SecurityArea.Roles.Rows.Cast<RoleSummary>().First(r => r.Role.Name == "Security Administrator"));
        var pimRole = (RoleDetailViewModel)premium.SelectedTab!;
        Settle();
        Render(premium, "pim-role-assignments-light", height: 1100);
        pimRole.SelectedSection = pimRole.Settings;
        for (var i = 0; i < 10; i++)
            Settle();
        pimRole.Settings.ApprovalRequired = true;
        Settle();
        Render(premium, "pim-role-settings-light", height: 1200);

        // Conditional Access (8b-1): the list with a policy in the preview, a policy's page, What If with results.
        premium.SelectedSection = premium.Sections.Single(s => s.Key == "security");
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "ca");
        premium.SelectedTab = premium.SecurityArea;
        for (var i = 0; i < 20; i++)
            Settle();
        var mfaPolicy = premium.SecurityArea.Policies.Rows.Cast<CaPolicyRow>().First(r => r.Policy.Name.Contains("admins", StringComparison.Ordinal));
        premium.SecurityArea.Policies.PreviewRow(mfaPolicy);
        Render(premium, "ca-light");
        premium.OpenCaPolicy(premium.SecurityArea.Policies.Rows.Cast<CaPolicyRow>().First(r => r.Policy.State == "disabled"));
        Settle();
        Render(premium, "ca-policy-light", height: 1100);
        premium.SelectedSection = premium.Sections.Single(s => s.Key == "security");
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "whatif");
        premium.SelectedTab = premium.SecurityArea;
        premium.Users.LoadAsync().GetAwaiter().GetResult();
        premium.SecurityArea.WhatIf.Person = premium.Users.Rows.Cast<UserSummary>().First(u => u.Security?.IsAdmin == true);
        premium.SecurityArea.WhatIf.CheckCommand.Execute(null);
        for (var i = 0; i < 20; i++)
            Settle();
        Render(premium, "ca-whatif-light", height: 1100);

        // The policy editor (8b-2): a new policy's starters, then one from a template.
        premium.OpenCaEditor(null);
        var caEditor = (CaPolicyEditorViewModel)premium.SelectedTab!;
        for (var i = 0; i < 20 && !caEditor.ShowStarters; i++)
            Settle();
        Render(premium, "ca-editor-starters-light", height: 1100);
        caEditor.StartCommand.Execute(caEditor.Templates.First(t => t.Name.Contains("admins", StringComparison.Ordinal)));
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "ca-editor-light", height: 2400);

        // Named locations and authentication strengths (8b-3): the list with the add form open.
        premium.SelectedSection = premium.Sections.Single(s => s.Key == "security");
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "locations");
        premium.SelectedTab = premium.SecurityArea;
        for (var i = 0; i < 20 && premium.SecurityArea.NamedLocations.Locations.Count == 0; i++)
            Settle();
        var locations = premium.SecurityArea.NamedLocations;
        locations.AddCommand.Execute(null);
        locations.Name = "Branch Office";
        locations.PlacesText = "198.51.100.0/24";
        Settle();
        Render(premium, "ca-locations-light", height: 1100);
        locations.CancelCommand.Execute(null);
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "strengths");
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "ca-strengths-light", height: 1100);

        // Authentication methods (8d-1): Temporary Access Pass open.
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "authmethods");
        premium.SelectedTab = premium.SecurityArea;
        for (var i = 0; i < 20 && premium.SecurityArea.AuthMethodsPage.Methods.Count == 0; i++)
            Settle();
        premium.SecurityArea.AuthMethodsPage.Selected = premium.SecurityArea.AuthMethodsPage.Methods.Single(m => m.Id == "TemporaryAccessPass");
        for (var i = 0; i < 5; i++)
            Settle();
        Render(premium, "auth-methods-light", height: 1100);
        premium.SecurityArea.AuthMethodsPage.Selected = premium.SecurityArea.AuthMethodsPage.Methods.Single(m => m.Id == "Sms");
        for (var i = 0; i < 5; i++)
            Settle();
        Render(premium, "auth-methods-sms-light", height: 1100);

        // Identity Protection (8d-2): risky users with a preview, then the detections.
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "riskyusers");
        for (var i = 0; i < 20 && premium.SecurityArea.RiskyUsers.Total == 0; i++)
            Settle();
        premium.SecurityArea.RiskyUsers.IsPreviewOpen = true;
        premium.SecurityArea.RiskyUsers.SelectedRow = premium.SecurityArea.RiskyUsers.Rows[0];
        Settle();
        Render(premium, "risky-users-light", height: 900);
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "riskdetections");
        for (var i = 0; i < 5; i++)
            Settle();
        Render(premium, "risk-detections-light", height: 900);

        // Audit log (8e): one finished search with a record in the preview.
        Tenantry.ViewModels.Records.AuditLogViewModel.CheckEvery = TimeSpan.Zero;
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "auditlog");
        var audit = premium.SecurityArea.AuditLog;
        audit.RecordTypes.Single(r => r.Value == "sharePointFileOperation").IsChecked = true;
        audit.SearchCommand.Execute(null);
        for (var i = 0; i < 40 && (audit.SelectedSearch?.Search.IsDone != true || audit.Results.Total == 0); i++)
            Settle();
        audit.Results.IsPreviewOpen = true;
        audit.Results.SelectedRow = audit.Results.Rows[0];
        Settle();
        Render(premium, "audit-log-light", height: 1100);

        // eDiscovery (8f-1): the cases with a preview, a case's holds, the hold editor, and what a search found.
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "cases");
        for (var i = 0; i < 20 && premium.SecurityArea.Cases.Total == 0; i++)
            Settle();
        premium.SecurityArea.Cases.IsPreviewOpen = true;
        premium.SecurityArea.Cases.SelectedRow = premium.SecurityArea.Cases.Rows.Cast<EdCase>().First(c => c.Name == "Vendor Contract Review");
        Settle();
        Render(premium, "ediscovery-cases-light", height: 900);
        premium.OpenCase(premium.SecurityArea.EDiscovery!.Cases.First(c => c.Name == "Vendor Contract Review"));
        var casePage = (EdCasePageViewModel)premium.SelectedTab!;
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "ediscovery-case-overview-light", height: 1000);
        casePage.SelectedSection = casePage.Sections.Single(s => s.Key == "holds");
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "ediscovery-case-holds-light", height: 1000);
        var holdForm = (Tenantry.ViewModels.Records.AppButtonForm)((Tenantry.ViewModels.Records.AppSection)casePage.SelectedSection).Cards[0].Form!;
        holdForm.ActCommand.Execute(null);
        var holdEditor = (Tenantry.ViewModels.Records.EdItemEditorViewModel)premium.Dialog!.Content;
        holdEditor.Name = "Keep invoices";
        holdEditor.Query = "subject:invoice AND sent>=2026-01-01";
        holdEditor.Mailboxes.Mode = holdEditor.Mailboxes.Modes.Single(m => m.Value == Tenantry.ViewModels.Records.PlacesEditor.Chosen);
        foreach (var who in premium.Users.Rows.Cast<UserSummary>().Where(u => u.Mailbox is not null).Take(2))
        {
            holdEditor.Mailboxes.Picker.Query = who.DisplayName;
            holdEditor.Mailboxes.Picker.PickCommand.Execute(holdEditor.Mailboxes.Picker.Results.First());
        }
        Settle();
        Render(premium, "ediscovery-hold-editor-light", height: 1100);
        premium.CloseDialogCommand.Execute(null);
        premium.OpenSearch(premium.SecurityArea.EDiscovery.Searches.First(s => s.Name == "Contract emails"));
        var searchPage = (EdSearchPageViewModel)premium.SelectedTab!;
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "ediscovery-search-overview-light", height: 1000);
        searchPage.SelectedSection = searchPage.Sections.Single(s => s.Key == "found");
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "ediscovery-search-found-light", height: 900);

        // Retention (8f-3): the policies, a policy's Where, the policy editor, the labels, the events.
        premium.SelectedTab = premium.SecurityArea;
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "retentionpolicies");
        for (var i = 0; i < 20 && premium.SecurityArea.RetentionPolicies.Total == 0; i++)
            Settle();
        premium.SecurityArea.RetentionPolicies.IsPreviewOpen = true;
        premium.SecurityArea.RetentionPolicies.SelectedRow = premium.SecurityArea.RetentionPolicies.Rows.Cast<RetentionPolicy>().First(p => p.Name == "Finance labels");
        Settle();
        Render(premium, "retention-policies-light", height: 900);
        premium.OpenPolicy(premium.SecurityArea.Retention!.Policies.First(p => p.Name == "Keep mail seven years"));
        var policyPage = (RetentionPolicyPageViewModel)premium.SelectedTab!;
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "retention-policy-overview-light", height: 900);
        policyPage.SelectedSection = policyPage.Sections.Single(s => s.Key == "where");
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "retention-policy-where-light", height: 800);
        premium.SecurityArea.RetentionPolicies.PrimaryAction!.Run!();
        Settle();
        Render(premium, "retention-policy-editor-light", height: 1500);
        premium.CloseDialogCommand.Execute(null);
        premium.SelectedTab = premium.SecurityArea;
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "retentionlabels");
        premium.SecurityArea.RetentionLabels.IsPreviewOpen = true;
        for (var i = 0; i < 10; i++)
            Settle();
        premium.SecurityArea.RetentionLabels.SelectedRow = premium.SecurityArea.RetentionLabels.Rows.Cast<RetentionLabel>().First(l => l.Name == "Contract");
        Settle();
        Render(premium, "retention-labels-light", height: 900);
        premium.SecurityArea.SelectedPage = SecurityAreaViewModel.Pages.Single(p => p.Key == "retentionevents");
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "retention-events-light", height: 900);

        // Reports (9): the health checks with their counts.
        premium.SelectedSection = premium.Sections.Single(s => s.Key == "reports");
        for (var i = 0; i < 20; i++)
            Settle();
        Render(premium, "reports-light", height: 1500);
        premium.Reports.SelectedPage = ReportsAreaViewModel.Pages.Single(p => p.Key == "signins");
        for (var i = 0; i < 20 && premium.Reports.SignIns.List.Total == 0; i++)
            Settle();
        premium.Reports.SignIns.List.IsPreviewOpen = true;
        premium.Reports.SignIns.List.SelectedRow = premium.Reports.SignIns.List.Rows.Cast<SignInEntry>().FirstOrDefault(s => !s.Succeeded) ?? premium.Reports.SignIns.List.Rows.FirstOrDefault();
        Settle();
        Render(premium, "sign-in-history-light", height: 900);
        premium.Reports.SelectedPage = ReportsAreaViewModel.Pages[0];

        // PowerShell console: two commands run, one typed; then Show PowerShell for a pending change.
        premium.OpenConsole(null);
        var console = (PowerShellConsoleViewModel)premium.SelectedTab!;
        Settle();
        foreach (var command in new[] { "Get-Mailbox -ResultSize 5 | Select-Object Name, PrimarySmtpAddress", "Set-Mailbox -Identity shared-desk -HiddenFromAddressListsEnabled $true" })
        {
            console.Input = command;
            console.RunCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        }
        console.Input = "Get-MgUser -Top 5";
        Settle();
        Render(premium, "powershell-console-light", height: 900);
        var somebody = premium.Users.Rows.Cast<UserSummary>().First();
        premium.ShowPowerShell([new Tenantry.Core.Changes.SetForwarding(new Tenantry.Core.Changes.ChangeTarget("user", somebody.Id, somebody.DisplayName, somebody.UserPrincipalName), null, false, "partner@example.org", true, true)]);
        Settle();
        Render(premium, "powershell-script-light", height: 900);
        premium.CloseDialog();
        premium.CloseTab(console);
        premium.SelectedSection = premium.Sections.Single(s => s.Key == "apps");
        Settle();

        // Apps (8c-1): the registrations list, a registration's secrets, an enterprise app's permissions.
        premium.AppsArea.Show("appregs");
        for (var i = 0; i < 20 && premium.SecurityArea.Registrations.Total == 0; i++)
            Settle();
        premium.SecurityArea.Registrations.SelectedRow =premium.SecurityArea.Registrations.Rows.Cast<AppRegistration>().First(r => r.Name == "Payroll Export");
        Settle();
        Render(premium, "apps-registrations-light", height: 900);
        premium.AppsArea.Show("enterprise");
        Settle();
        Render(premium, "apps-enterprise-light", height: 900);
        premium.OpenAppRegistration(premium.SecurityArea.Apps!.Registrations.First(r => r.Name == "Payroll Export"));
        var registrationPage = (AppRegistrationPageViewModel)premium.SelectedTab!;
        registrationPage.SelectedSection = registrationPage.Sections.Single(s => s.Key == "credentials");
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "app-registration-credentials-light", height: 1000);
        registrationPage.SelectedSection = registrationPage.Sections.Single(s => s.Key == "permissions");
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "app-registration-permissions-light", height: 1000);
        premium.OpenAppRegistration(premium.SecurityArea.Apps!.Registrations.First(r => r.Name == "Website Sign-In"));
        var websitePage = (AppRegistrationPageViewModel)premium.SelectedTab!;
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "app-registration-overview-light", height: 1100);
        premium.OpenEnterpriseApp(premium.SecurityArea.Apps.EnterpriseApps.First(e => e.Name == "Fabrikam Whiteboard"));
        var enterprisePage = (EnterpriseAppPageViewModel)premium.SelectedTab!;
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "app-enterprise-overview-light", height: 1100);
        premium.OpenEnterpriseApp(premium.SecurityArea.Apps.EnterpriseApps.First(e => e.Name == "Old Reporting Tool"));
        var samlPage = (EnterpriseAppPageViewModel)premium.SelectedTab!;
        samlPage.SelectedSection = samlPage.Sections.Single(s => s.Key == "sso");
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "app-enterprise-sso-light", height: 1500);
        premium.SelectedTab = enterprisePage;
        enterprisePage.SelectedSection = enterprisePage.Sections.Single(s => s.Key == "permissions");
        for (var i = 0; i < 10; i++)
            Settle();
        Render(premium, "app-enterprise-permissions-light", height: 1100);

        // New Group: a shared mailbox with two people given access.
        editing.Groups.RunPrimaryActionCommand.Execute(null);
        var newGroup = (Tenantry.ViewModels.Records.NewGroupViewModel)editing.Dialog!.Content;
        Settle();
        newGroup.Kind = Tenantry.ViewModels.Records.NewGroupViewModel.Kinds.Single(k => k.Kind == GroupKind.SharedMailbox);
        newGroup.Name = "Front Desk";
        foreach (var who in editing.Users.Rows.Cast<UserSummary>().Where(u => u.Kind == UserKind.Member).Take(2))
        {
            newGroup.MemberPicker.Query = who.DisplayName;
            newGroup.MemberPicker.PickCommand.Execute(newGroup.MemberPicker.Results.First());
        }
        Settle();
        Render(editing, "new-group-light", height: 1300);
        editing.CloseDialogCommand.Execute(null);

        // New User: started from a colleague, with the folded parts open.
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "users");
        editing.Users.RunPrimaryActionCommand.Execute(null);
        var newUser = (Tenantry.ViewModels.Records.NewUserViewModel)editing.Dialog!.Content;
        Settle();
        var copied = editing.Users.Rows.Cast<UserSummary>().First(u => u.Kind == UserKind.Member && u.Department is not null && u.Licenses.Count > 0);
        newUser.CopyFrom.Query = copied.DisplayName;
        newUser.CopyFrom.PickCommand.Execute(newUser.CopyFrom.Results.First());
        newUser.FirstName = "Pat";
        newUser.LastName = "Lee";
        newUser.ShowJob = true;
        for (var i = 0; i < 10; i++)
            Settle();
        Render(editing, "new-user-light", height: 1500);
        editing.CloseDialogCommand.Execute(null);

        // Import from CSV: a made-up file with a new person, an update and two rows to fix.
        editing.Users.RunSecondaryActionCommand.Execute(null);
        var import = (Tenantry.ViewModels.Records.ImportUsersViewModel)editing.Dialog!.Content;
        var people = editing.Users.Rows.Cast<UserSummary>().Where(u => u.Kind == UserKind.Member).Take(2).ToArray();
        import.LoadAsync("new-starters.csv",
            "Sign-In Name,First Name,Last Name,Department,Job Title,Licenses,Groups,Manager\n" +
            $"pat.lee@northgate.example,Pat,Lee,Finance,Clerk,Microsoft 365 Business Basic,Finance,{people[0].UserPrincipalName}\n" +
            $"{people[1].UserPrincipalName},,,Operations,Supervisor,,,\n" +
            "sam.ray@northgate.example,Sam,Ray,,,Gold Plan,,\n" +
            "kim.fox@elsewhere.example,Kim,Fox,,,,,\n").GetAwaiter().GetResult();
        Settle();
        Render(editing, "import-users-light", height: 1200);
        editing.CloseDialogCommand.Execute(null);
        editing.SelectedSection = editing.Sections.Single(s => s.Key == "users");
        editing.SelectedTab = page;
        // Demo people aren't test objects, so Test mode would (rightly) refuse the reset.
        editing.Pending.TurnOffTestModeCommand.Execute(null);
        editing.Pending.StartTurnOffCommand.Execute(null);
        editing.Pending.TurnOffText = editing.TenantName;
        editing.Pending.TurnOffTestModeCommand.Execute(null);
        page.ResetPasswordCommand.Execute(null);
        ((Tenantry.ViewModels.Records.ResetPasswordViewModel)editing.Dialog!.Content).StageCommand.Execute(null);
        editing.Pending.ApplyCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        editing.Pending.ApplyCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Render(editing, "password-reveal-light");

        // Several reset at once: Copy all, Save as file, Close.
        foreach (var other in editing.Users.Rows.Cast<UserSummary>().Skip(3).Take(2))
        {
            editing.OpenUser(other);
            Settle();
            ((UserDetailViewModel)editing.SelectedTab!).ResetPasswordCommand.Execute(null);
            ((Tenantry.ViewModels.Records.ResetPasswordViewModel)editing.Dialog!.Content).StageCommand.Execute(null);
        }
        editing.Pending.ApplyCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        editing.Pending.ApplyCommand.ExecuteAsync(null).GetAwaiter().GetResult();
        Render(editing, "password-reveal-many-light", height: 1100);
        // Not copied: the first Close asks, the second closes.
        editing.Pending.CloseCommand.Execute(null);
        Render(editing, "password-reveal-close-confirm-light", height: 1100);
        editing.Pending.CloseCommand.Execute(null);
    }

    // A synced tenant: the sidebar shows when the local copy was last brought up to date.
    var synced = new MainViewModel(connector.ConnectDemo() with
    {
        ListState = new Tenantry.Core.Lists.MemoryListStateStore(), Sync = new SnapshotSync(), SyncSettings = new MemorySyncSettingsStore(),
    }, () => { });
    synced.Users.LoadAsync().GetAwaiter().GetResult();
    Render(synced, $"users-synced-{suffix}");
    // Settings: how often each part of the local copy is read, and when it last was.
    synced.OpenSettingsCommand.Execute(null);
    Render(synced, $"settings-{suffix}");
    // Settings › Passwords: the tenant's password style, with an example.
    var settings = (SettingsViewModel)synced.Dialog!.Content;
    settings.SelectedArea = settings.SettingsAreas.Single(a => a.Key == "passwords");
    Render(synced, $"settings-passwords-{suffix}");
    // Settings › Updates (an unpacked copy, as the snapshots run).
    settings.SelectedArea = settings.SettingsAreas.Single(a => a.Key == "updates");
    Render(synced, $"settings-updates-{suffix}");
    // A pattern, part by part (a made-up format).
    // A fresh Settings for it: earlier captures' windows stay bound to the first one and would push their radio buttons back.
    synced.OpenSettingsCommand.Execute(null);
    var patternSettings = (SettingsViewModel)synced.Dialog!.Content;
    patternSettings.SelectedArea = patternSettings.SettingsAreas.Single(a => a.Key == "passwords");
    var passwords = patternSettings.Passwords!;
    passwords.UsePattern = true;
    passwords.PatternText = "U2 l4 D2-4 '-' S1";
    Render(synced, $"settings-password-pattern-{suffix}", height: 1100);
    passwords.UseDefaultCommand.Execute(null);
    synced.CloseDialog();

    // Mid-sync: the spinning icon, the step, the moving bar and the background line; then Settings showing it.
    var paused = new PausedSync();
    var busy = new MainViewModel(connector.ConnectDemo() with
    {
        ListState = new Tenantry.Core.Lists.MemoryListStateStore(), Sync = paused, SyncSettings = new MemorySyncSettingsStore(),
    }, () => { });
    // Pumped, not blocked on: its sync awaits on the UI thread, which a GetResult() would deadlock.
    var starting = busy.InitializeAsync();
    for (var deadline = DateTime.UtcNow.AddSeconds(20); !starting.IsCompleted && DateTime.UtcNow < deadline;)
    {
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(5);
    }
    if (!starting.IsCompleted)
        throw new InvalidOperationException("The paused tenant didn't start within 20 s");
    paused.RaiseBackground();
    busy.RefreshCommand.Execute(null);
    Render(busy, $"syncing-{suffix}");
    if (full)
    {
        // Later frames of the moving bar, to check it stays inside its column.
        foreach (var ms in new[] { 400, 900, 1500 })
            Render(busy, $"syncing-bar-{ms}-light", during: _ => Thread.Sleep(ms));
    }
    busy.OpenSettingsCommand.Execute(null);
    Render(busy, $"settings-syncing-{suffix}");
    paused.Release.SetResult();
    busy.CloseDialog();
    if (full)
    {
        // The new mailbox views: nearly full, with the storage and reply columns shown.
        foreach (var c in synced.Users.Columns.Where(c => c.Key is UserFields.StorageUsed or UserFields.AutoReply))
            c.IsVisible = true;
        synced.Users.ApplyView(synced.Users.Views.Single(v => v.View.Id == "nearly-full"));
        Render(synced, "users-nearly-full-light");
    }

    if (full)
    {
        preview.OpenUser((UserSummary)preview.Users.Rows[0]);
        Render(preview, "user-detail-light");
    }
}

Console.WriteLine($"Snapshots written to {output}");
return 0;

MainViewModel Main()
{
    var main = new MainViewModel(connector.ConnectDemo() with { ListState = new Tenantry.Core.Lists.MemoryListStateStore() }, () => { });
    // The demo directory answers synchronously, so this completes without a message loop.
    main.InitializeAsync().GetAwaiter().GetResult();
    return main;
}

static void Pick(DataListViewModel list, string field, bool hide, params string[] values)
{
    list.EditFilter(list.FilterFields.Single(f => f.Key == field));
    var editor = (ChoiceFilterEditor)list.Editor!;
    foreach (var v in editor.Values)
        v.IsChecked = values.Contains(v.Value);
    editor.HideSelected = hide;
    list.ApplyFilter();
}

// Presses the drag handle of row `index` in the named list and moves the pointer `dy` pixels
// without releasing, leaving the drag in progress for the capture.
/// <summary>Clicks a row's checkbox (the index-th one shown), with Shift held when asked.</summary>
static void ClickCheck(MainWindow window, int index, bool shift)
{
    var grid = window.GetVisualDescendants().OfType<DataGrid>().First(g => g.IsVisible);
    var check = grid.GetVisualDescendants().OfType<DataGridRow>()
        .OrderBy(r => r.TranslatePoint(new Point(0, 0), grid)!.Value.Y)
        .ElementAt(index)
        .GetVisualDescendants().OfType<CheckBox>().First();
    var at = check.TranslatePoint(new Point(check.Bounds.Width / 2, check.Bounds.Height / 2), window)!.Value;
    var modifiers = shift ? RawInputModifiers.Shift : RawInputModifiers.None;
    window.MouseMove(at, modifiers);
    window.MouseDown(at, MouseButton.Left, modifiers);
    window.MouseUp(at, MouseButton.Left, modifiers);
    Dispatcher.UIThread.RunJobs();
}

static void DragHandle(MainWindow window, string listName, int index, double dy)
{
    var list = window.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == listName);
    var handle = list.ContainerFromIndex(index)!.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("draghandle"));
    var start = handle.TranslatePoint(new Point(handle.Bounds.Width / 2, handle.Bounds.Height / 2), window)!.Value;
    window.MouseMove(start);
    window.MouseDown(start, MouseButton.Left);
    for (var step = 1; step <= 6; step++)
    {
        window.MouseMove(start + new Point(0, dy * step / 6), RawInputModifiers.LeftMouseButton);
        Dispatcher.UIThread.RunJobs();
    }
}

void Render(object page, string name, int width = 1440, int height = 900, Action<MainWindow>? during = null)
{
    // TENANTRY_SHOTS=users,device- saves only the screens whose names start with one of these (all
    // still render: later screens build on what earlier ones did).
    var skip = Environment.GetEnvironmentVariable("TENANTRY_SHOTS") is { Length: > 0 } only
        && !only.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(p => name.StartsWith(p, StringComparison.Ordinal));
    var shell = new ShellViewModel(connector);
    shell.ShowPage(page);
    var window = new MainWindow { Width = width, Height = height, DataContext = shell };
    window.Show();
    Settle();
    if (during is not null)
    {
        during(window);
        // Let the transitions (under 200 ms) finish on the wall clock before capturing.
        for (var i = 0; i < 12; i++)
        {
            Thread.Sleep(25);
            Settle();
        }
    }
    if (skip)
    {
        window.Close();
        return;
    }
    using var frame = window.CaptureRenderedFrame()
        ?? throw new InvalidOperationException($"No frame rendered for {name}");
#pragma warning disable CS0618 // the encoder-options overload adds nothing for a plain PNG
    frame.Save(Path.Combine(output, name + ".png"));
#pragma warning restore CS0618
    window.Close();
    Console.WriteLine($"  {name}.png");
}

static void Settle()
{
    for (var i = 0; i < 10; i++)
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    }
}

/// <summary>Accepts every change and does nothing (snapshots never apply).</summary>
sealed class NoopExecutor : Tenantry.Core.Changes.IChangeExecutor
{
    public Task<Tenantry.Core.Changes.ApplyResult> ApplyAsync(Tenantry.Core.Changes.ChangeOp change, CancellationToken cancellationToken = default) =>
        Task.FromResult(new Tenantry.Core.Changes.ApplyResult(Tenantry.Core.Changes.ChangeOutcome.Applied,
            Reveal: change switch
            {
                Tenantry.Core.Changes.ResetPassword => "Kp7r-Xw3n-Bq9t-Hm4s",
                Tenantry.Core.Changes.CreateTemporaryAccessPass => "Tap7Kq2!wX",
                _ => null,
            }));
}

/// <summary>A sync that last ran a few minutes ago and never runs again (nothing to fetch in a snapshot).</summary>
sealed class SnapshotSync : ITenantSync
{
    public DateTimeOffset? LastSyncedAt { get; } = DateTimeOffset.Now.AddMinutes(-4);

    public bool IsPersistent => true;

    public IReadOnlyList<string> Notes => [];

    public Task<int> SyncAsync(IProgress<string>? progress = null, SyncScope scope = SyncScope.Changes, CancellationToken cancellationToken = default) => Task.FromResult(0);

    public IReadOnlyList<SyncArea> Areas =>
    [
        new("Users", "Everyone in the directory, their licenses and status (changes only)", LastSyncedAt, "Every 10 Minutes"),
        new("Groups", "Groups with their members and owners (changes only)", LastSyncedAt, "Every 10 Minutes"),
        new("Licenses", "The tenant's licenses and how many are left", LastSyncedAt, "Every 10 Minutes"),
        new("Last Sign-In Times", "When each person last signed in", DateTimeOffset.Now.AddMinutes(-34), "Every Hour"),
        new("Domains and Teams", "The tenant's domains, and which groups are Teams", DateTimeOffset.Now.AddMinutes(-34), "Every Hour"),
        new("Mailboxes", "Mailbox types, addresses, forwarding, address list; who can use shared mailboxes", DateTimeOffset.Now.AddMinutes(-34), "Every Hour"),
        new("Automatic Replies", "Whether each mailbox is replying; one read per mailbox, in the background", DateTimeOffset.Now.AddMinutes(-31), "Every Hour"),
        new("Mailbox Sizes", "Storage used against the quota; one read per mailbox, in the background", DateTimeOffset.Now.AddMinutes(-91), "Every 4 Hours"),
    ];
}

/// <summary>A sync paused partway (a step reported, the background read running), for the mid-sync snapshot.</summary>
sealed class PausedSync : ITenantSync
{
    public TaskCompletionSource Release { get; } = new();
    public DateTimeOffset? LastSyncedAt { get; } = DateTimeOffset.Now.AddMinutes(-4);
    public bool IsPersistent => true;
    public IReadOnlyList<string> Notes => [];
    public string? BackgroundStatus => "Mailbox sizes: 120 of 604";
    public event EventHandler? BackgroundStatusChanged;

    public void RaiseBackground() => BackgroundStatusChanged?.Invoke(this, EventArgs.Empty);

    public async Task<int> SyncAsync(IProgress<string>? progress = null, SyncScope scope = SyncScope.Changes, CancellationToken cancellationToken = default)
    {
        if (scope == SyncScope.Changes)
            return 0;
        progress?.Report("Shared mailbox access: 5 of 13…");
        await Release.Task;
        return 0;
    }
}

/// <summary>Fictional saved tenants; the demo for everything else.</summary>
sealed class SnapshotConnector(ConnectedTenant demo) : ITenantConnector
{
    static readonly DateTimeOffset Now = DateTimeOffset.Now;

    public IReadOnlyList<TenantProfile> LoadProfiles() =>
    [
        new("a", "Northgate Partners", "00000000-0000-0000-0000-00000000000a", "northgate.example", "app", Now.AddMonths(-3), "admin@northgate.example", Now.AddHours(-2), IsDefault: true),
        new("b", "Fabrikam Foundation", "00000000-0000-0000-0000-00000000000b", "fabrikam.example", "app", Now.AddMonths(-1), "it@fabrikam.example", Now.AddDays(-6)),
        new("c", "Tailspin Toys", "00000000-0000-0000-0000-00000000000c", "tailspin.example", "app", Now.AddMonths(-2), "ops@tailspin.example", Now.AddDays(-20)),
        new("d", "Woodgrove Clinic", "00000000-0000-0000-0000-00000000000d", "woodgrove.example", "app", Now.AddMonths(-5), "admin@woodgrove.example", Now.AddDays(-40)),
        new("e", "Litware Academy", "00000000-0000-0000-0000-00000000000e", "litware.example", "app", Now.AddMonths(-6), "it@litware.example"),
    ];

    public void RemoveProfile(string profileId) { }

    public void SetDefaultProfile(string? profileId) { }

    public Task<ConnectedTenant> ConnectAsync(TenantProfile profile, CancellationToken cancellationToken = default) => Task.FromResult(demo);

    public ConnectedTenant ConnectDemo() => demo;

    public Task<SetupOutcome> SetUpAutomaticallyAsync(IProgress<string> progress, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<TenantProfile> AddManualAsync(string tenantId, string clientId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

/// <summary>A view model with one text value, for the behavior check.</summary>
sealed partial class IdleProbe : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    public partial string Text { get; set; } = "";
}
