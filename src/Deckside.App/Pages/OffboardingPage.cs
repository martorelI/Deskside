using System.Diagnostics;
using System.Runtime.Versioning;
using Deckside.App.Ui;
using Deckside.Core.Directory;
using Deckside.Core.Plans;
using Deckside.Core.Procedures;
using Deckside.Core.Profiles;
using Deckside.Core.Text;
using Deckside.Operations;
using static Deckside.App.Ui.Text;

namespace Deckside.App.Pages;

/// <summary>
/// Offboarding with the procedure of the settings: find the account, preview every change (rule 4), confirm,
/// run. The previous state and the groups are saved in the record first, so it can be reverted by hand.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class OffboardingPage : Page
{
    private readonly TextBox account = Make.Input(width: 260);
    private readonly Label name = Make.Label("—");
    private readonly Label title = Make.Label("—");
    private readonly Label dn = Make.Label("—");
    private readonly Label state = Make.Label("—");
    private readonly Card found = new(S("Account"));
    private readonly TextBox reason = Make.Input(width: 420);
    private readonly TextBox ticket = Make.Input(width: 220);
    private readonly RadioButton groupsNone = Make.Radio(S("Keep the groups"));
    private readonly RadioButton groupsManaged = Make.Radio(S("Remove groups of profiles"));
    private readonly RadioButton groupsAll = Make.Radio(S("Remove every group (except protected ones)"));
    private readonly TextBox preview = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = Theme.Mono, BorderStyle = BorderStyle.FixedSingle,
        BackColor = Theme.Background, Dock = DockStyle.Fill,
    };
    private readonly Banner banner = new();
    private readonly Button previewButton;
    private readonly Button run;
    private readonly Button openRecord;
    private DirectoryObject? user;
    private OffboardingPlan? plan;
    private string lastRecord = "";

    public OffboardingPage(MainForm shell)
        : base(shell, S("Offboarding"), S("Disable an account and move it, with the changes of the offboarding procedure in Settings. Nothing is deleted."))
    {
        var list = new CardList();
        var search = list.Add(new Card(S("Find the account"), S("sAMAccountName (pre-Windows 2000 name). It is looked for in the search base of the offboarding procedure.")));
        var find = Make.Primary(S("Search"), async (_, _) => await FindAsync());
        find.Margin = new Padding(8, 0, 0, 4);
        account.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                await FindAsync();
            }
        };
        search.Add(Make.Row(account, find));

        var info = new Fields(150);
        info.Add(S("Name"), name);
        info.Add(S("Title"), title);
        info.Add("DN", dn);
        info.Add(S("State"), state);
        found.Add(info);
        found.Visible = false;
        list.Add(found);

        var details = list.Add(new Card(S("Offboarding")));
        var fields = new Fields(150);
        fields.Add(S("Reason") + " *", reason);
        fields.Add(S("Ticket") + (App.Settings.RequireTicket ? " *" : ""), ticket);
        fields.Add(S("Groups"), new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Controls = { groupsNone, groupsManaged, groupsAll }, Margin = Padding.Empty });
        details.Add(fields);
        foreach (var c in new Control[] { reason, ticket, groupsNone, groupsManaged, groupsAll })
        {
            c.TextChanged += (_, _) => DataChanged();
            if (c is RadioButton r)
            {
                r.CheckedChanged += (_, _) => DataChanged();
            }
        }

        var result = list.Add(new Card(S("Preview"), S("Exactly what will change. Nothing is changed until you confirm.")));
        var host = new Panel { Height = 300, Dock = DockStyle.Top, Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top };
        host.Controls.Add(preview);
        result.Add(host);

        var body = new Panel { Dock = DockStyle.Fill };
        body.Controls.Add(list);
        body.Controls.Add(banner);
        SetBody(body);

        openRecord = Action(Make.Secondary(S("Open record"), (_, _) => OpenRecord()));
        openRecord.Enabled = false;
        previewButton = Action(Make.Secondary(S("Preview"), async (_, _) => await PreviewAsync()));
        run = Action(Make.Danger(S("Disable and move"), async (_, _) => await RunAsync()));
        UpdateButtons();
    }

    public override void Activated()
    {
        var mode = App.Settings.Offboarding.GroupRemoval;
        groupsNone.Checked = mode == GroupRemoval.None;
        groupsManaged.Checked = mode == GroupRemoval.Managed;
        groupsAll.Checked = mode == GroupRemoval.All;
        var problems = OffboardingPlanner.ScopeProblems(App.Settings, Tr);
        if (problems.Count > 0)
        {
            banner.Show("⚠  " + string.Join("   ", problems), Theme.Danger, Theme.DangerSoft);
        }

        account.Focus();
        UpdateButtons();
    }

    protected override void UpdateButtons()
    {
        previewButton.Enabled = !Shell.Busy && user is not null;
        run.Enabled = !Shell.Busy && plan is { CanExecute: true };
        openRecord.Enabled = !Shell.Busy && lastRecord.Length > 0;
    }

    private void DataChanged()
    {
        if (plan is not null)
        {
            plan = null;
            banner.Show(S("The data changed: preview again."), Theme.WarningColor, Theme.WarningSoft);
            UpdateButtons();
        }
    }

    private async Task FindAsync()
    {
        plan = null;
        user = null;
        found.Visible = false;
        preview.Clear();
        var sam = account.Text.Trim();
        if (sam.Length == 0)
        {
            return;
        }

        var directory = App.Directory;
        var settings = App.Settings;
        var result = await Shell.RunAsync(F("Looking for {0}...", sam), _ =>
        {
            var o = OffboardingOperation.Find(directory, settings, sam);
            return new Lookup(o, o is not null && directory.IsProtectedFromDeletion(o.Dn));
        });
        if (result is null || IsDisposed)
        {
            UpdateButtons();
            return;
        }

        if (result.User is null)
        {
            banner.Show("⚠  " + F("No account {0} was found in the search base of the offboarding procedure.", sam), Theme.WarningColor, Theme.WarningSoft);
            UpdateButtons();
            return;
        }

        user = result.User;
        name.Text = user.Get("displayName") ?? user.Get("cn") ?? "";
        title.Text = user.Get("title") ?? "—";
        dn.Text = user.Dn;
        var disabled = user.AccountControl.HasFlag(UserAccountControl.AccountDisable);
        state.Text = (disabled ? S("Disabled") : S("Enabled")) + "   ·   " + F("{0} groups", user.GetAll("memberOf").Count) +
                     (result.Protected ? "   ·   " + S("protected from accidental deletion") : "");
        found.Visible = true;
        banner.Show(null, Theme.Muted, Theme.Background);
        Shell.SetStatus(F("{0} found.", user.SamAccountName));
        UpdateButtons();
    }

    private OffboardingRequest Request() => new()
    {
        Reason = reason.Text.Trim(),
        Ticket = ticket.Text.Trim(),
        Operator = App.Directory.Info.BoundAs.Length > 0 ? App.Directory.Info.BoundAs : Environment.UserDomainName + "\\" + Environment.UserName,
        RemoveManagedGroups = groupsManaged.Checked,
        RemoveAllGroups = groupsAll.Checked,
    };

    private async Task PreviewAsync()
    {
        if (user is null)
        {
            return;
        }

        var target = user;
        var request = Request();
        var directory = App.Directory;
        var settings = App.Settings;
        var result = await Shell.RunAsync(S("Preparing the preview..."), _ =>
            OffboardingOperation.Plan(directory, settings, ProfileCatalog.Empty, target, request, Deckside.Core.Time.SystemClock.Instance, Tr));
        if (result is null || IsDisposed)
        {
            return;
        }

        plan = result;
        Shell.SetStatus(result.CanExecute ? S("Preview ready.") : S("The preview has errors."));
        preview.Text = PlanText.Render(result, Tr).Replace("\n", Environment.NewLine, StringComparison.Ordinal);
        banner.Show(result.CanExecute ? "✓  " + S("Check the preview and press \"Disable and move\".")
                : "⚠  " + string.Join("   ", result.Issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Message).Take(3)),
            result.CanExecute ? Theme.Success : Theme.Danger, result.CanExecute ? Theme.SuccessSoft : Theme.DangerSoft);
        UpdateButtons();
    }

    private async Task RunAsync()
    {
        if (plan is not { CanExecute: true })
        {
            return;
        }

        if (!Dialogs.Ask(FindForm(), F("Disable {0} and move it to {1}? Every change of the preview will be applied.", plan.SamAccountName, plan.TargetOu)))
        {
            return;
        }

        var current = plan;
        var directory = App.Directory;
        var settings = App.Settings;
        var evidence = App.Paths.Offboarding;
        var result = await Shell.RunAsync(F("Offboarding {0}...", current.SamAccountName), _ =>
            OffboardingOperation.Execute(directory, settings, current, Deckside.Core.Time.SystemClock.Instance, Tr, evidence));
        if (result is null || IsDisposed)
        {
            return;
        }

        preview.Text = string.Join(Environment.NewLine, result.Log);
        lastRecord = result.EvidenceFolder;
        plan = null;
        user = null;
        found.Visible = false;
        banner.Show(result.Success ? "✓  " + F("{0} offboarded. Record: {1}", current.SamAccountName, result.EvidenceFolder)
                : "⚠  " + F("Finished with problems ({0}). See the log and the record: {1}", result.Status, result.EvidenceFolder),
            result.Success ? Theme.Success : Theme.Danger, result.Success ? Theme.SuccessSoft : Theme.DangerSoft);
        Shell.SetStatus(result.Status);
        UpdateButtons();
    }

    private void OpenRecord()
    {
        try
        {
            Process.Start(new ProcessStartInfo(lastRecord) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Dialogs.Error(FindForm(), ex.Message);
        }
    }

    private sealed record Lookup(DirectoryObject? User, bool Protected);
}
