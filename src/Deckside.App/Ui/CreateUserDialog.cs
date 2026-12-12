using System.Runtime.Versioning;
using Deckside.Core.Procedures;
using Deckside.Core.Profiles;
using Deckside.Core.Security;
using Deckside.Core.Text;
using Deckside.Operations;
using static Deckside.App.Ui.Text;

namespace Deckside.App.Ui;

/// <summary>
/// "New user" with the procedure of the settings: the form is built from its fields; "Preview" shows exactly
/// what will be written (rule 4) and "Create" runs only that preview, after a confirmation.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class CreateUserDialog : Form
{
    private readonly AppState app;
    private readonly UserCreationSettings procedure;
    private readonly Dictionary<string, Control> inputs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ComboBox pattern;
    private readonly TextBox account = Make.Input(width: 220);
    private readonly TextBox ticket = Make.Input(width: 220);
    private readonly TextBox password = Make.Input(password: true, width: 220);
    private readonly TextBox confirm = Make.Input(password: true, width: 220);
    private readonly TextBox preview = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false, Font = Theme.Mono, BorderStyle = BorderStyle.FixedSingle,
        BackColor = Theme.Background, Height = 260, Dock = DockStyle.Fill,
    };
    private readonly Banner banner = new();
    private readonly Button previewButton;
    private readonly Button create;
    private UserCreationPlan? plan;

    public CreateUserDialog(AppState app)
    {
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        this.app = app;
        procedure = app.Settings.UserCreation;
        Text = S("New user");
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        MinimizeBox = false;
        ClientSize = new Size(860, 780);
        MinimumSize = new Size(700, 600);
        BackColor = Theme.Background;
        Font = Theme.Body;

        var list = new CardList();
        var data = list.Add(new Card(S("Data of the new user"), S("The fields and the way each attribute is built come from the new-user procedure in Settings.")));
        var fields = new Fields(200);
        foreach (var f in procedure.Fields)
        {
            Control input = f.Choices.Count > 0
                ? Make.Combo(f.Choices, Math.Max(0, IndexOf(f.Choices, f.Default)), 320)
                : Make.Input(f.Default, width: 320);
            input.TextChanged += (_, _) => DataChanged();
            inputs[f.Key] = input;
            fields.Add((f.Label.Length > 0 ? f.Label : f.Key) + (f.Required ? " *" : ""), input);
        }

        pattern = Make.Combo(procedure.AccountPatterns.Select(a => a.Label + "   (" + a.Pattern + ")"), 0, 320);
        pattern.SelectedIndexChanged += (_, _) => DataChanged();
        account.PlaceholderText = S("empty = next of the pattern");
        account.TextChanged += (_, _) => DataChanged();
        ticket.TextChanged += (_, _) => DataChanged();
        if (procedure.AccountPatterns.Count > 1)
        {
            fields.Add(S("Account pattern"), pattern);
        }

        fields.Add(S("Account (pre-Windows 2000)"), account);
        fields.Add(S("Ticket") + (app.Settings.RequireTicket ? " *" : ""), ticket);
        if (procedure.TypedPassword)
        {
            fields.Add(S("Initial password") + " *", password);
            fields.Add(S("Confirm the password") + " *", confirm);
        }
        else
        {
            fields.Full(Make.Note(S("A password is generated and shown only once, after creating the account.")));
        }

        data.Add(fields);

        var result = list.Add(new Card(S("Preview"), S("Exactly what will be written. Nothing is changed until you press \"Create\".")));
        var previewHost = new Panel { Height = 280, Dock = DockStyle.Top };
        previewHost.Controls.Add(preview);
        previewHost.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        result.Add(previewHost);

        previewButton = Make.Secondary(S("Preview"), async (_, _) => await PreviewAsync());
        create = Make.Primary(S("Create"), async (_, _) => await CreateAsync());
        create.Enabled = false;
        var close = Make.Secondary(S("Close"), (_, _) => Close());
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(16, 10, 16, 10), BackColor = Theme.Surface };
        buttons.Controls.Add(close);
        buttons.Controls.Add(create);
        buttons.Controls.Add(previewButton);
        Controls.Add(list);
        Controls.Add(banner);
        Controls.Add(buttons);
        CancelButton = close;
    }

    /// <summary>True after an account was created (the list behind should be refreshed).</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool AccountCreated { get; private set; }

    private static int IndexOf(IReadOnlyList<string> items, string value) =>
        items.Select((v, i) => (v, i)).FirstOrDefault(x => string.Equals(x.v, value, StringComparison.OrdinalIgnoreCase)).i;

    private void DataChanged()
    {
        if (plan is not null)
        {
            plan = null;
            create.Enabled = false;
            banner.Show(S("The data changed: preview again."), Theme.WarningColor, Theme.WarningSoft);
        }
    }

    private UserCreationRequest Request() => new()
    {
        Fields = inputs.ToDictionary(kv => kv.Key, kv => kv.Value.Text, StringComparer.OrdinalIgnoreCase),
        AccountPattern = procedure.AccountPatterns.Count == 0 ? "" : procedure.AccountPatterns[Math.Max(0, pattern.SelectedIndex)].Label,
        ManualAccount = account.Text.Trim(),
        Ticket = ticket.Text.Trim(),
    };

    private async Task PreviewAsync()
    {
        var request = Request();
        var directory = app.Directory;
        var settings = app.Settings;
        Busy(true);
        try
        {
            var result = await Task.Run(() => UserCreationOperation.Plan(directory, settings, ProfileCatalog.Empty, request, Deckside.Core.Time.SystemClock.Instance, Tr));
            plan = result;
            preview.Text = PlanText.Render(result, Tr).Replace("\n", Environment.NewLine, StringComparison.Ordinal);
            if (result.CanExecute)
            {
                banner.Show("✓  " + F("Ready to create {0} ({1}).", result.SamAccountName, result.Cn), Theme.Success, Theme.SuccessSoft);
            }
            else
            {
                banner.Show("⚠  " + string.Join("   ", result.Issues.Where(i => i.Severity == Deckside.Core.Plans.IssueSeverity.Error).Select(i => i.Message).Take(3)), Theme.Danger, Theme.DangerSoft);
            }

            create.Enabled = result.CanExecute;
        }
        catch (Deckside.Directory.DirectoryException ex)
        {
            banner.Show("⚠  " + Messages.ForCode(ex.Code) + " " + ex.Detail, Theme.Danger, Theme.DangerSoft);
        }
        finally
        {
            Busy(false);
        }
    }

    private async Task CreateAsync()
    {
        if (plan is null || !plan.CanExecute)
        {
            return;
        }

        string initial;
        var generated = !procedure.TypedPassword;
        if (generated)
        {
            initial = PasswordGenerator.Generate(Math.Clamp(app.Settings.Password.Length, PasswordGenerator.MinimumLength, PasswordGenerator.MaximumLength));
        }
        else
        {
            if (password.Text != confirm.Text)
            {
                banner.Show("⚠  " + S("The passwords do not match."), Theme.Danger, Theme.DangerSoft);
                return;
            }

            var problems = PasswordRules.Problems(password.Text, app.Settings.Password.MinimumLength, plan.SamAccountName, plan.Value("displayName"));
            if (problems.Count > 0)
            {
                banner.Show("⚠  " + F("The password does not meet the rules: {0}", string.Join(", ", problems)), Theme.Danger, Theme.DangerSoft);
                return;
            }

            initial = password.Text;
        }

        if (!Dialogs.Ask(this, F("Create the account {0} ({1}) in {2}?", plan.SamAccountName, plan.Cn, plan.TargetOu)))
        {
            return;
        }

        var current = plan;
        var directory = app.Directory;
        var settings = app.Settings;
        var evidence = app.Paths.Users;
        Busy(true);
        try
        {
            var result = await Task.Run(() => UserCreationOperation.Execute(directory, settings, current, initial, Deckside.Core.Time.SystemClock.Instance, Tr, evidence));
            preview.Text = string.Join(Environment.NewLine, result.Log);
            AccountCreated = result.Status is "CREATED" or "PARTIAL";
            plan = null;
            create.Enabled = false;
            if (result.Success)
            {
                banner.Show("✓  " + F("{0} created. Record: {1}", current.SamAccountName, result.EvidenceFolder), Theme.Success, Theme.SuccessSoft);
                if (generated)
                {
                    PasswordDialog.Show(this, current.SamAccountName, initial);
                }
            }
            else
            {
                banner.Show("⚠  " + F("Finished with problems ({0}). See the log and the record: {1}", result.Status, result.EvidenceFolder), Theme.Danger, Theme.DangerSoft);
                if (generated && result.Status == "PARTIAL")
                {
                    PasswordDialog.Show(this, current.SamAccountName, initial);
                }
            }
        }
        finally
        {
            password.Clear();
            confirm.Clear();
            Busy(false);
        }
    }

    private void Busy(bool busy)
    {
        UseWaitCursor = busy;
        previewButton.Enabled = !busy;
        if (busy)
        {
            create.Enabled = false;
        }
    }
}

/// <summary>Shows a generated password once, with Copy; the clipboard is cleared after 30 seconds.</summary>
[SupportedOSPlatform("windows")]
internal static class PasswordDialog
{
    public static void Show(IWin32Window owner, string account, string password)
    {
        using var f = new Form
        {
            AutoScaleDimensions = new SizeF(96F, 96F),
            AutoScaleMode = AutoScaleMode.Dpi,
            Text = S("Initial password"),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            ClientSize = new Size(520, 230),
            BackColor = Theme.Surface,
            Font = Theme.Body,
            Padding = new Padding(20),
        };
        var note = Make.Note(F("Initial password of {0}. It is shown only now and is not saved anywhere; the user must change it at next logon.", account));
        note.Dock = DockStyle.Top;
        var box = new TextBox { Text = password, ReadOnly = true, Font = Theme.MonoLarge, Dock = DockStyle.Top, BorderStyle = BorderStyle.FixedSingle, BackColor = Theme.Background };
        var copy = Make.Secondary(S("Copy"), (_, _) =>
        {
            Clipboard.SetText(password);
            var timer = new System.Windows.Forms.Timer { Interval = 30000 };
            timer.Tick += (_, _) =>
            {
                timer.Dispose();
                try
                {
                    if (Clipboard.ContainsText() && Clipboard.GetText() == password)
                    {
                        Clipboard.Clear();
                    }
                }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                }
            };
            timer.Start();
        });
        var ok = Make.Primary(S("Close"));
        ok.DialogResult = DialogResult.OK;
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft };
        buttons.Controls.Add(ok);
        buttons.Controls.Add(copy);
        f.Controls.Add(buttons);
        f.Controls.Add(box);
        f.Controls.Add(note);
        f.AcceptButton = ok;
        f.ShowDialog(owner);
        box.Clear();
    }
}
