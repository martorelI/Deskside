using System.Diagnostics;
using System.Runtime.Versioning;
using Deckside.App.Ui;
using Deckside.Core.Remote;
using Deckside.Operations;
using static Deckside.App.Ui.Text;

namespace Deckside.App.Pages;

/// <summary>
/// Predefined commands over WinRM on the computers of an OU (inside the master OU): choose the OU, tick the
/// computers, choose the command. Reads run at once, changes ask, a restart shows the strong warning with the
/// list. Every run is recorded in the Logs folder (REMOTE_...).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class RemotePage : Page
{
    private readonly TextBox ou = Make.Input(width: 520);
    private readonly CheckBox subOus = Make.Check(S("Include sub-OUs"), true);
    private readonly TextBox filter = Make.Input(width: 260);
    private readonly Label selectedCount = Make.Note("");
    private readonly DataGridView computers = Make.Grid();
    private readonly ComboBox command;
    private readonly Label description = Make.Note("");
    private readonly Label kind = Make.Label("", Theme.BodyBold);
    private readonly NumericUpDown delay = Make.Number(300, 0, RemoteScripts.MaxDelaySeconds);
    private readonly TextBox message = Make.Input(width: 520);
    private readonly Fields parameters = new(150);
    private readonly TextBox freeScript = new()
    {
        Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, AcceptsReturn = true, AcceptsTab = true, Font = Theme.Mono, Height = 170,
        BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 4, 0, 4), Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top,
    };
    private readonly Label freeWarning = Make.Note("", Theme.Danger);
    private List<RemoteCommand?> options = [];
    private readonly DataGridView results = Make.Grid();
    private readonly Card resultsCard = new(S("Results"));
    private readonly Button selectPending;
    private readonly Banner banner = new();
    private readonly Button run;
    private readonly Button openRecord;
    private List<RemoteTarget> targets = [];
    private readonly TargetSelection chosen = new();
    private IReadOnlyList<RemoteResult> last = [];
    private string lastCommand = "";
    private string lastRecord = "";

    public RemotePage(MainForm shell)
        : base(shell, S("Remote commands"), S("Predefined commands over WinRM on the computers of an OU. Every run is recorded."))
    {
        var list = new CardList();

        // ---- computers ----
        var pick = list.Add(new Card(S("Computers"), S("Choose an OU inside the master OU, load its computers and tick the ones to work on.")));
        ou.ReadOnly = true;
        var choose = Make.Secondary(S("Choose OU..."), (_, _) => ChooseOu());
        var load = Make.Primary(S("Load computers"), async (_, _) => await LoadAsync());
        choose.Margin = load.Margin = new Padding(8, 0, 0, 4);
        pick.Add(Make.Row(ou, choose, load));
        pick.Add(subOus);
        filter.PlaceholderText = S("Filter by name or operating system...");
        filter.TextChanged += (_, _) => FillComputers();
        var all = Make.Secondary(S("All"), (_, _) => Tick(_ => true));
        var none = Make.Secondary(S("None"), (_, _) => Tick(_ => false));
        var enabled = Make.Secondary(S("Only enabled"), (_, _) => Tick(t => t.Enabled));
        foreach (var b in new[] { all, none, enabled })
        {
            b.Margin = new Padding(8, 0, 0, 4);
        }

        selectedCount.Margin = new Padding(12, 8, 0, 0);
        pick.Add(Make.Row(filter, all, none, enabled, selectedCount));
        // The check boxes are never edited by the grid (an edited cell keeps a stale value when "All" / "None"
        // change it from code): a click or the space bar toggles the selection, and the cell only shows it.
        computers.Columns.Add(new DataGridViewCheckBoxColumn { Name = "pick", HeaderText = "", Width = 40, AutoSizeMode = DataGridViewAutoSizeColumnMode.None, ReadOnly = true });
        foreach (var (key, title, weight) in new[] { ("name", S("Name"), 60), ("host", S("DNS name"), 110), ("os", S("Operating system"), 90), ("logon", S("Last logon"), 50), ("state", S("State"), 40) })
        {
            computers.Columns.Add(new DataGridViewTextBoxColumn { Name = key, HeaderText = title, ReadOnly = true, FillWeight = weight });
        }

        // MouseDown fires once per press (also for each press of a double click), so fast clicks are not lost.
        computers.MouseDown += (_, e) =>
        {
            var hit = computers.HitTest(e.X, e.Y);
            if (e.Button == MouseButtons.Left && hit.Type == DataGridViewHitTestType.Cell && hit.ColumnIndex == 0 && hit.RowIndex >= 0)
            {
                Toggle(computers.Rows[hit.RowIndex]);
            }
        };
        computers.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Space && computers.CurrentRow is { } row)
            {
                Toggle(row);
                e.Handled = e.SuppressKeyPress = true;
            }
        };
        pick.Add(Framed(computers, 280));

        // ---- command ----
        var cmd = list.Add(new Card(S("Command")));
        command = Make.Combo([], 0, 420);
        command.SelectedIndexChanged += (_, _) => CommandChanged();
        cmd.Add(Make.Row(command, kind));
        kind.Margin = new Padding(12, 6, 0, 0);
        cmd.Add(description);
        freeWarning.Text = S("Deckside cannot validate what a free command does: it only checks that the PowerShell is well written. It runs with administrator rights on every selected computer, exactly as typed.");
        freeWarning.Font = Theme.BodyBold;
        freeWarning.MaximumSize = new Size(900, 0);
        freeScript.Text = "# " + S("Example: return an object to get columns, or text for the Output column") + Environment.NewLine +
                          "[pscustomobject]@{ Version = (Get-Item 'C:\\Windows\\System32\\ntoskrnl.exe').VersionInfo.ProductVersion }";
        cmd.Add(freeWarning);
        cmd.Add(freeScript);
        parameters.Add(S("Delay (seconds)"), delay);
        parameters.Add(S("Message for the user"), message);
        cmd.Add(parameters);

        // ---- results ----
        selectPending = Make.Secondary(S("Select only those with a pending restart"), (_, _) => SelectPending());
        selectPending.Visible = false;
        resultsCard.Add(selectPending);
        results.CellFormatting += (_, e) =>
        {
            if (e.ColumnIndex == 1 && e.Value is string s && e.CellStyle is not null)
            {
                e.CellStyle.ForeColor = s == RemoteResult.Ok ? Theme.Success : Theme.Danger;
            }
        };
        resultsCard.Add(Framed(results, 300));
        resultsCard.Visible = false;
        list.Add(resultsCard);

        var body = new Panel { Dock = DockStyle.Fill };
        body.Controls.Add(list);
        body.Controls.Add(banner);
        SetBody(body);

        openRecord = Action(Make.Secondary(S("Open record"), (_, _) => Open(lastRecord)));
        run = Action(Make.Primary(S("Run on the selected computers"), async (_, _) => await RunAsync()));
        LoadOptions();
        UpdateButtons();
    }

    /// <summary>Built-in commands, then the custom ones of the settings, then the free command (if allowed).</summary>
    private void LoadOptions()
    {
        var previous = command.SelectedIndex >= 0 && command.SelectedIndex < options.Count ? options[command.SelectedIndex]?.Code ?? RemoteCommands.FreeCode : "";
        var remote = App.Settings.Remote;
        options = [.. RemoteCommands.All, .. remote.CustomCommands.Select(c => c.ToCommand())];
        if (remote.AllowFreeCommand)
        {
            options.Add(null);
        }

        command.Items.Clear();
        command.Items.AddRange([.. options.Select(o => o is null ? S("Free command...") : o.Code.StartsWith("CUSTOM:", StringComparison.Ordinal) ? "★ " + o.Title : Tr.T(o.Title))]);
        var index = options.FindIndex(o => (o?.Code ?? RemoteCommands.FreeCode) == previous);
        command.SelectedIndex = index >= 0 ? index : 0;
        CommandChanged();
    }

    public override void Activated()
    {
        LoadOptions();
        if (ou.Text.Length == 0)
        {
            ou.Text = App.Settings.ComputersOU.Length > 0 ? App.Settings.ComputersOU : App.Settings.MasterOU;
        }

        if (message.Text.Length == 0)
        {
            delay.Value = Math.Clamp(App.Settings.Remote.RestartDelaySeconds, 0, RemoteScripts.MaxDelaySeconds);
            message.Text = App.Settings.Remote.RestartMessage;
        }

        UpdateButtons();
    }

    protected override void UpdateButtons()
    {
        run.Enabled = !Shell.Busy && chosen.Count > 0;
        openRecord.Enabled = !Shell.Busy && lastRecord.Length > 0;
        UpdateCount();
    }

    private bool IsFree => command.SelectedIndex >= 0 && command.SelectedIndex < options.Count && options[command.SelectedIndex] is null;

    private RemoteCommand Selected => IsFree ? RemoteCommands.Free(freeScript.Text) : options[Math.Max(0, command.SelectedIndex)]!;

    private static Panel Framed(Control grid, int height)
    {
        var frame = new Panel { Height = height, BackColor = Theme.Border, Padding = new Padding(1), Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top, Margin = new Padding(0, 4, 0, 4) };
        frame.Controls.Add(grid);
        return frame;
    }

    private void CommandChanged()
    {
        if (options.Count == 0)
        {
            return;
        }

        var c = Selected;
        description.Text = c.Code.StartsWith("CUSTOM:", StringComparison.Ordinal)
            ? (c.Description.Length > 0 ? c.Description + "  " : "") + S("(custom command of the settings)")
            : Tr.T(c.Description);
        (kind.Text, kind.ForeColor) = IsFree ? (S("Not validated"), Theme.Danger) : c.Kind switch
        {
            RemoteCommandKind.Read => (S("Read only"), Theme.Success),
            RemoteCommandKind.Change => (S("Changes the computers"), Theme.WarningColor),
            _ => (S("Interrupts the users"), Theme.Danger),
        };
        freeScript.Visible = freeWarning.Visible = IsFree;
        parameters.Visible = !IsFree && (c.UsesDelay || c.UsesMessage);
    }

    private void ChooseOu()
    {
        var master = App.Settings.MasterOU;
        if (master.Length == 0)
        {
            banner.Show("⚠  " + Messages.ForCode("MASTER_OU_NOT_CONFIGURED"), Theme.Danger, Theme.DangerSoft);
            return;
        }

        var picked = OuPickerDialog.ChooseOne(FindForm()!, App.Directory, master, ou.Text, S("OU of the computers"));
        if (picked is not null)
        {
            ou.Text = picked;
        }
    }

    private async Task LoadAsync()
    {
        var dn = ou.Text.Trim();
        var directory = App.Directory;
        var settings = App.Settings;
        var deep = subOus.Checked;
        var loaded = await Shell.RunAsync(S("Reading the computers..."), token => RemoteCommandOperation.Computers(directory, settings, dn, deep, token));
        if (loaded is null || IsDisposed)
        {
            return;
        }

        targets = [.. loaded];
        chosen.Clear();
        FillComputers();
        banner.Show(null, Theme.Muted, Theme.Background);
        Shell.SetStatus(F("{0} computers in {1}.", targets.Count, dn));
    }

    private void FillComputers()
    {
        var text = filter.Text.Trim();
        computers.SuspendLayout();
        computers.Rows.Clear();
        foreach (var t in targets.Where(t => text.Length == 0 || t.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || t.OperatingSystem.Contains(text, StringComparison.OrdinalIgnoreCase)))
        {
            var i = computers.Rows.Add(chosen.Contains(t.Host), t.Name, t.Host, t.OperatingSystem,
                t.LastLogon?.ToLocalTime().ToString("yyyy-MM-dd", Culture) ?? "—", t.Enabled ? S("Enabled") : S("Disabled"));
            computers.Rows[i].Tag = t;
        }

        computers.ResumeLayout();
        UpdateButtons();
    }

    /// <summary>Ticks or unticks the computers shown (the filter applies); the others keep their state.</summary>
    private void Tick(Func<RemoteTarget, bool> on)
    {
        foreach (DataGridViewRow row in computers.Rows)
        {
            if (row.Tag is RemoteTarget t)
            {
                chosen.Set(t.Host, on(t));
                row.Cells[0].Value = chosen.Contains(t.Host);
            }
        }

        UpdateButtons();
    }

    private void Toggle(DataGridViewRow row)
    {
        if (row.Tag is RemoteTarget t)
        {
            row.Cells[0].Value = chosen.Toggle(t.Host);
            UpdateButtons();
        }
    }

    private void UpdateCount() => selectedCount.Text = F("{0} of {1} selected", chosen.Count, targets.Count);

    private async Task RunAsync()
    {
        var c = Selected;
        var selected = targets.Where(t => chosen.Contains(t.Host)).ToList();
        if (selected.Count == 0)
        {
            return;
        }

        var title = Tr.T(c.Title);
        var names = string.Join(Environment.NewLine, selected.Select(t => "  " + t.Host));
        if (IsFree && c.Script.Trim().Length == 0)
        {
            banner.Show("⚠  " + S("Type the command first."), Theme.Danger, Theme.DangerSoft);
            return;
        }

        // Custom and free commands: the PowerShell must at least be well written (checked here, not run).
        if (IsFree || c.Code.StartsWith("CUSTOM:", StringComparison.Ordinal))
        {
            var script = c.Script;
            var syntax = await Shell.RunAsync(S("Checking the PowerShell syntax..."), _ => PowerShellRunner.CheckSyntax(script));
            if (syntax is null || IsDisposed)
            {
                return;
            }

            if (syntax.Count > 0)
            {
                banner.Show("⚠  " + S("The PowerShell is not well written, nothing was sent:") + " " + string.Join("   ", syntax.Take(3)), Theme.Danger, Theme.DangerSoft);
                return;
            }
        }

        var confirmed = IsFree
            ? Dialogs.Warn(FindForm(),
                S("Deckside cannot validate what this command does. It only checked that the PowerShell is well written; what it changes, deletes or stops is your responsibility. It runs with administrator rights on every computer of the list, exactly as typed, and it is recorded.") +
                Environment.NewLine + Environment.NewLine + S("Command:") + Environment.NewLine + c.Script + Environment.NewLine + Environment.NewLine + names,
                F("Free command: {0} computers", selected.Count))
            : c.Kind switch
        {
            RemoteCommandKind.Read => true,
            RemoteCommandKind.Change => Dialogs.Ask(FindForm(), F("Run \"{0}\" on {1} computers?", title, selected.Count) + Environment.NewLine + Environment.NewLine + names),
            _ => Dialogs.Warn(FindForm(),
                F("\"{0}\" on {1} computers. Signed-in users see the message and the computer restarts after {2} seconds; unsaved work can be lost. It can be cancelled with \"Cancel a scheduled restart\" before the time runs out.", title, selected.Count, (int)delay.Value) +
                Environment.NewLine + Environment.NewLine + S("Message:") + " " + message.Text + Environment.NewLine + Environment.NewLine + names,
                F("{0}: {1} computers", title, selected.Count)),
        };
        if (!confirmed)
        {
            return;
        }

        var settings = App.Settings;
        var dn = ou.Text.Trim();
        var credential = App.SessionCredential;
        var who = App.Directory.Info.BoundAs.Length > 0 ? App.Directory.Info.BoundAs : Environment.UserDomainName + "\\" + Environment.UserName;
        var seconds = (int)delay.Value;
        var text = message.Text;
        var root = App.Paths.Logs;
        var outcome = await Shell.RunAsync(F("Running \"{0}\" on {1} computers...", title, selected.Count), token =>
            RemoteCommandOperation.Run(new PowerShellRunner(), settings, dn, selected, c, seconds, text, who, credential?.UserName, credential?.Password,
                Deckside.Core.Time.SystemClock.Instance, Tr, root, token));
        if (IsDisposed || outcome.Results is null)
        {
            return;
        }

        last = outcome.Results;
        lastCommand = c.Code;
        lastRecord = outcome.EvidenceFolder;
        ShowResults();
        var ok = last.Count(r => r.Status == RemoteResult.Ok);
        banner.Show((ok == last.Count ? "✓  " : "⚠  ") + F("{0}: {1} of {2} computers answered OK. Record: {3}", title, ok, last.Count, lastRecord),
            ok == last.Count ? Theme.Success : Theme.WarningColor, ok == last.Count ? Theme.SuccessSoft : Theme.WarningSoft);
        Shell.SetStatus(F("{0} of {1} OK.", ok, last.Count));
        UpdateButtons();
    }

    private void ShowResults()
    {
        var columns = RemoteCommandOperation.Columns(last);
        results.SuspendLayout();
        results.Rows.Clear();
        results.Columns.Clear();
        results.Columns.Add("computer", S("Computer"));
        results.Columns.Add("status", S("Status"));
        foreach (var col in columns)
        {
            results.Columns.Add(col, col);
        }

        results.Columns.Add("error", S("Error"));
        foreach (var r in last)
        {
            results.Rows.Add([r.Computer, r.Status, .. columns.Select(col => (object)(r.Value(col) ?? "")), r.Error]);
        }

        results.ResumeLayout();
        resultsCard.Visible = true;
        selectPending.Visible = lastCommand == "PENDING_REBOOT";
    }

    /// <summary>After "Pending restart": tick only the computers that answered Pending = True (e.g. to restart them).</summary>
    private void SelectPending()
    {
        var pending = last.Where(r => string.Equals(r.Value("Pending"), "True", StringComparison.OrdinalIgnoreCase)).Select(r => r.Computer).ToHashSet(StringComparer.OrdinalIgnoreCase);
        filter.Clear();
        Tick(t => pending.Contains(t.Host));
        Shell.SetStatus(F("{0} computers with a pending restart selected.", pending.Count));
    }

    private void Open(string path)
    {
        if (path.Length == 0)
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Dialogs.Error(FindForm(), ex.Message);
        }
    }
}
