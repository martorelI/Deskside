using System.Runtime.Versioning;
using Deckside.App.Ui;
using Deckside.Core.Directory;
using Deckside.Core.Settings;
using Deckside.Directory;
using static Deckside.App.Ui.Text;

namespace Deckside.App.Pages;

/// <summary>
/// The settings that matter for the scope. The master OU is the limit of everything: the other OUs must be
/// inside it (an OU outside it is cleared when saving) and every write is checked against it.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class SettingsPage : Page
{
    private readonly ComboBox language = Make.Combo(["English", "Español"], 0, 200);
    private readonly TextBox server = Make.Input();
    private readonly NumericUpDown port = Make.Number(0, 0, 65535);
    private readonly CheckBox ldaps = Make.Check(S("Use LDAPS (certificate)"));
    private readonly TextBox domain = Make.Input();
    private readonly TextBox masterOu = Make.Input(width: 560);
    private readonly TextBox usersOu = Make.Input(width: 560);
    private readonly TextBox computersOu = Make.Input(width: 560);
    private readonly TextBox disabledOu = Make.Input(width: 560);
    private readonly CheckBox subOus = Make.Check(S("Include sub-OUs of the users and computers OUs"));
    private readonly CheckBox ticket = Make.Check(S("A ticket is required for every change"));
    private readonly TextBox reportBase = Make.Input(width: 560);
    private readonly ListBox excluded = new() { Width = 560, Height = 110, Font = Theme.Body, BorderStyle = BorderStyle.FixedSingle, IntegralHeight = false, HorizontalScrollbar = true, Margin = new Padding(0, 2, 0, 6) };
    private readonly TextBox excludedDn = Make.Input(width: 420);
    private readonly NumericUpDown inactiveDays = Make.Number(90, 1, 3650);
    private readonly NumericUpDown warningDays = Make.Number(14, 0, 365);
    private readonly NumericUpDown badPasswords = Make.Number(3, 1, 1000);
    private readonly NumericUpDown machineDays = Make.Number(60, 1, 3650);
    private readonly CheckBox preciseDate = Make.Check(S("Precise \"disabled since\" date (replication metadata; one extra read per disabled object)"));
    private readonly TextBox unsupportedOs = Make.Input(width: 560);
    private readonly TextBox creationJson = ProcedureEditor();
    private readonly TextBox offboardingJson = ProcedureEditor();
    private readonly Label procedureProblems = Make.Note("", Theme.Danger);
    private readonly NumericUpDown throttle = Make.Number(32, 1, 256);
    private readonly NumericUpDown remoteTimeout = Make.Number(120, 10, 3600);
    private readonly CheckBox remoteSsl = Make.Check(S("WinRM over HTTPS"));
    private readonly NumericUpDown remotePort = Make.Number(0, 0, 65535);
    private readonly NumericUpDown restartDelay = Make.Number(600, 0, Deckside.Core.Remote.RemoteScripts.MaxDelaySeconds);
    private readonly TextBox restartMessage = Make.Input(width: 560);
    private readonly CheckBox allowFree = Make.Check(S("Offer the free command (typed at the moment, not validated)"));
    private readonly TextBox customJson = ProcedureEditor();
    private readonly Label customProblems = Make.Note("", Theme.Danger);
    private readonly Banner banner = new();
    private readonly Label warnings = Make.Note("", Theme.WarningColor);
    private readonly Card warningsCard = new(S("Warnings"));

    public SettingsPage(MainForm shell)
        : base(shell, S("Settings"), S("Credentials are never saved. The naming rules of users and computers will be configured here too."))
    {
        var list = new CardList();

        warningsCard.Add(warnings);
        list.Add(warningsCard);

        var scope = list.Add(new Card(S("Scope"), S("Nothing is ever created, changed or moved outside the master OU, including group memberships. The other OUs must be inside it.")));
        var scopeFields = new Fields();
        scopeFields.Add(S("Master OU"), masterOu);
        scopeFields.Add(S("Users OU"), usersOu);
        scopeFields.Add(S("Computers OU"), computersOu);
        scopeFields.Add(S("Disabled OU"), disabledOu);
        scopeFields.Add("", subOus);
        scopeFields.Add("", ticket);
        scope.Add(scopeFields);
        masterOu.PlaceholderText = "OU=Managed,DC=example,DC=local";

        var reports = list.Add(new Card(S("Reports"), S("Reports only read, so the base OU may be any OU (empty = the master OU). Objects inside an excluded OU are left out, with everything below it.")));
        var reportFields = new Fields();
        reportBase.PlaceholderText = S("Empty = master OU");
        reportFields.Add(S("Base OU"), reportBase);
        reportFields.Add(S("Excluded OUs"), excluded);
        excludedDn.PlaceholderText = "OU=Archive,OU=Staff,DC=example,DC=local";
        var choose = Make.Secondary(S("Choose OUs..."), (_, _) => ChooseOus());
        var add = Make.Secondary(S("Add"), (_, _) => AddExcluded());
        var remove = Make.Secondary(S("Remove"), (_, _) => RemoveExcluded());
        reportFields.Add("", Make.Row(choose, remove));
        reportFields.Add(S("Add by DN"), Make.Row(excludedDn, add));
        reportFields.Add(S("Inactive after (days)"), inactiveDays);
        reportFields.Add(S("Warn before expiry (days)"), warningDays);
        reportFields.Add(S("Bad password attempts"), badPasswords);
        reportFields.Add(S("Old machine password (days)"), machineDays);
        reportFields.Add("", preciseDate);
        reportFields.Add(S("Unsupported OS"), unsupportedOs);
        reportFields.Full(Make.Note(S("Unsupported OS: texts separated by ';' that are looked for in the operating system name, e.g. Windows 7; Server 2012.")));
        reports.Add(reportFields);

        var procedures = list.Add(new Card(S("Procedures"), S("How users are created and offboarded. Each attribute is an expression, e.g. upper(trim(surname)) + \" \" + proper(trim(given)). Fixed texts go in quotes.")));
        procedures.Add(Make.Label(S("New user"), Theme.BodyBold));
        procedures.Add(creationJson);
        procedures.Add(Make.Label(S("Offboarding"), Theme.BodyBold));
        procedures.Add(offboardingJson);
        procedures.Add(Make.Row(Make.Secondary(S("Validate"), (_, _) => ValidateProcedures(out _, out _)), Make.Secondary(S("Restore defaults"), (_, _) => RestoreProcedures())));
        procedures.Add(procedureProblems);
        var help = Make.Note(S("Functions:") + Environment.NewLine + string.Join(Environment.NewLine, Deckside.Core.Expressions.Expression.Functions.Values.Select(f => "  " + f.Help)) +
            Environment.NewLine + S("A form field is written by its Key; $name is a value computed above ($sam, $domain, $mail...). In fallbacks, $n counts 2, 3... In offboarding, attr(\"title\") is the current value and ticket, reason, operator are the typed data."));
        help.MaximumSize = new Size(900, 0);
        procedures.Add(help);

        var remote = list.Add(new Card(S("Remote commands"), S("WinRM. Custom commands appear next to the built-in ones; the kind (Read, Change, Disruptive) decides the confirmation.")));
        var remoteFields = new Fields();
        remoteFields.Add(S("Computers at a time"), throttle);
        remoteFields.Add(S("Time limit (seconds)"), remoteTimeout);
        remoteFields.Add("", remoteSsl);
        remoteFields.Add(S("Port"), Make.Row(remotePort, Make.Note(S("0 = default (5985 / 5986)"))));
        remoteFields.Add(S("Restart delay (seconds)"), restartDelay);
        remoteFields.Add(S("Restart message"), restartMessage);
        remoteFields.Add("", allowFree);
        remote.Add(remoteFields);
        remote.Add(Make.Label(S("Custom commands"), Theme.BodyBold));
        remote.Add(customJson);
        remote.Add(Make.Row(Make.Secondary(S("Validate"), async (_, _) => await ValidateCustomAsync()), Make.Secondary(S("Add an example"), (_, _) => AddCustomExample())));
        remote.Add(customProblems);

        var connection = list.Add(new Card(S("Connection"), S("Used at the next start: the login window proposes it.")));
        var connectionFields = new Fields();
        connectionFields.Add(S("Server (IP or name)"), server);
        connectionFields.Add(S("Port"), Make.Row(port, Make.Note(S("0 = default (389 / 636)"))));
        connectionFields.Add("", ldaps);
        connectionFields.Add(S("Domain"), domain);
        connectionFields.Full(Make.Note(S("Domain: empty = taken from the master OU.")));
        connection.Add(connectionFields);

        var general = list.Add(new Card(S("General")));
        var generalFields = new Fields();
        generalFields.Add(S("Language"), language);
        generalFields.Full(Make.Note(S("The language changes at the next start.")));
        general.Add(generalFields);

        var body = new Panel { Dock = DockStyle.Fill };
        body.Controls.Add(list);
        body.Controls.Add(banner);
        SetBody(body);

        Action(Make.Secondary(S("Check the master OU"), async (_, _) => await VerifyAsync()));
        Action(Make.Primary(S("Save"), (_, _) => Save()));
    }

    public override void Activated()
    {
        Fill(App.Settings);
        ShowWarnings(App.Warnings);
    }

    private void Fill(AppSettings s)
    {
        language.SelectedIndex = s.Language == "es" ? 1 : 0;
        server.Text = s.Server;
        port.Value = Math.Clamp(s.Port, 0, 65535);
        ldaps.Checked = s.UseLdaps;
        domain.Text = s.Domain;
        masterOu.Text = s.MasterOU;
        usersOu.Text = s.UsersOU;
        computersOu.Text = s.ComputersOU;
        disabledOu.Text = s.DisabledOU;
        subOus.Checked = s.IncludeSubOUs;
        ticket.Checked = s.RequireTicket;
        throttle.Value = Math.Clamp(s.Remote.ThrottleLimit, 1, 256);
        remoteTimeout.Value = Math.Clamp(s.Remote.TimeoutSeconds, 10, 3600);
        remoteSsl.Checked = s.Remote.UseSsl;
        remotePort.Value = Math.Clamp(s.Remote.Port, 0, 65535);
        restartDelay.Value = Math.Clamp(s.Remote.RestartDelaySeconds, 0, Deckside.Core.Remote.RemoteScripts.MaxDelaySeconds);
        restartMessage.Text = s.Remote.RestartMessage;
        allowFree.Checked = s.Remote.AllowFreeCommand;
        customJson.Text = ToJson(s.Remote.CustomCommands);
        customProblems.Text = "";
        creationJson.Text = ToJson(s.UserCreation);
        offboardingJson.Text = ToJson(s.Offboarding);
        procedureProblems.Text = "";
        reportBase.Text = s.Report.BaseOU;
        excluded.Items.Clear();
        excluded.Items.AddRange([.. s.Report.ExcludedOUs]);
        inactiveDays.Value = Math.Clamp(s.Report.InactiveDays, 1, 3650);
        warningDays.Value = Math.Clamp(s.Report.ExpiryWarningDays, 0, 365);
        badPasswords.Value = Math.Clamp(s.Report.BadPasswordThreshold, 1, 1000);
        machineDays.Value = Math.Clamp(s.Report.MachinePasswordMaxDays, 1, 3650);
        preciseDate.Checked = s.Report.PreciseDisableDate;
        unsupportedOs.Text = string.Join("; ", s.Report.UnsupportedOs);
    }

    private static TextBox ProcedureEditor() => new()
    {
        Multiline = true, ScrollBars = ScrollBars.Both, WordWrap = false, AcceptsReturn = true, AcceptsTab = true, Font = Theme.Mono, Height = 260,
        BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 2, 0, 8), Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top,
    };

    private static readonly System.Text.Json.JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string ToJson<T>(T value) =>
        System.Text.Json.JsonSerializer.Serialize(value, Indented).Replace("\n", Environment.NewLine, StringComparison.Ordinal);

    private static T? FromJson<T>(string text, List<string> problems, string label) where T : class
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<T>(text, new System.Text.Json.JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
            });
        }
        catch (System.Text.Json.JsonException ex)
        {
            problems.Add(label + ": " + ex.Message);
            return null;
        }
    }

    /// <summary>Reads both editors; returns false (and shows the problems) if they cannot be used.</summary>
    private bool ValidateProcedures(out Deckside.Core.Procedures.UserCreationSettings? creation, out OffboardingSettings? offboarding)
    {
        var problems = new List<string>();
        creation = FromJson<Deckside.Core.Procedures.UserCreationSettings>(creationJson.Text, problems, S("New user"));
        offboarding = FromJson<OffboardingSettings>(offboardingJson.Text, problems, S("Offboarding"));
        if (creation is not null)
        {
            problems.AddRange(Deckside.Core.Procedures.UserCreationProcedure.Validate(creation).Select(p => S("New user") + ": " + p));
        }

        if (offboarding is not null)
        {
            problems.AddRange(Deckside.Core.Plans.OffboardingPlanner.Validate(offboarding).Select(p => S("Offboarding") + ": " + p));
        }

        procedureProblems.ForeColor = problems.Count == 0 ? Theme.Success : Theme.Danger;
        procedureProblems.Text = problems.Count == 0 ? "✓  " + S("Both procedures are valid.") : string.Join(Environment.NewLine, problems.Select(p => "•  " + p));
        return creation is not null && offboarding is not null;
    }

    /// <summary>Structure of the list, then the PowerShell syntax of every script (checked on this computer, not run).</summary>
    private async Task ValidateCustomAsync()
    {
        var problems = new List<string>();
        var commands = FromJson<List<Deckside.Core.Remote.CustomRemoteCommand>>(customJson.Text, problems, S("Custom commands"));
        if (commands is not null)
        {
            problems.AddRange(Deckside.Core.Remote.CustomRemoteCommand.Validate(commands));
            var scripts = commands.Where(c => c.Script.Trim().Length > 0).ToList();
            var syntax = await Shell.RunAsync(S("Checking the PowerShell syntax..."), _ =>
                scripts.SelectMany(c => Deckside.Operations.PowerShellRunner.CheckSyntax(c.Script).Select(e => c.Name + ": " + e)).ToList());
            if (syntax is not null)
            {
                problems.AddRange(syntax);
            }
        }

        customProblems.ForeColor = problems.Count == 0 ? Theme.Success : Theme.Danger;
        customProblems.Text = problems.Count == 0 ? "✓  " + S("The custom commands are valid.") : string.Join(Environment.NewLine, problems.Select(p => "•  " + p));
    }

    private void AddCustomExample()
    {
        var problems = new List<string>();
        var commands = FromJson<List<Deckside.Core.Remote.CustomRemoteCommand>>(customJson.Text, problems, S("Custom commands")) ?? [];
        commands.Add(new Deckside.Core.Remote.CustomRemoteCommand
        {
            Name = "Example: Chrome version",
            Description = "Version of Google Chrome installed on the computer.",
            Kind = Deckside.Core.Remote.RemoteCommandKind.Read,
            Script = "$p = 'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe'" + Environment.NewLine +
                     "[pscustomobject]@{ Chrome = $(if (Test-Path $p) { (Get-Item $p).VersionInfo.ProductVersion } else { '-' }) }",
        });
        customJson.Text = ToJson(commands);
    }

    private void RestoreProcedures()
    {
        if (!Dialogs.Ask(FindForm(), S("Replace both procedures with the defaults? Your changes are lost when you save.")))
        {
            return;
        }

        creationJson.Text = ToJson(new Deckside.Core.Procedures.UserCreationSettings());
        offboardingJson.Text = ToJson(new OffboardingSettings());
        banner.Show("⚠  " + S("Remember to save."), Theme.WarningColor, Theme.WarningSoft);
    }

    private void ChooseOus()
    {
        var baseOu = reportBase.Text.Trim().Length > 0 ? reportBase.Text.Trim() : masterOu.Text.Trim();
        if (!DistinguishedName.IsValid(baseOu))
        {
            banner.Show("⚠  " + S("Set the master OU or the report base OU first."), Theme.WarningColor, Theme.WarningSoft);
            return;
        }

        var chosen = OuPickerDialog.Choose(FindForm()!, App.Directory, baseOu, [.. excluded.Items.Cast<string>()]);
        if (chosen is null)
        {
            return;
        }

        // Exclusions outside this base OU (chosen with another base) are kept.
        var outside = excluded.Items.Cast<string>().Where(d => !DistinguishedName.IsDescendantOf(d, baseOu)).ToList();
        excluded.Items.Clear();
        excluded.Items.AddRange([.. outside.Concat(chosen)]);
        banner.Show("⚠  " + S("Remember to save."), Theme.WarningColor, Theme.WarningSoft);
    }

    private void AddExcluded()
    {
        var dn = excludedDn.Text.Trim();
        if (!DistinguishedName.IsValid(dn))
        {
            banner.Show("⚠  " + S("That is not a valid DN."), Theme.Danger, Theme.DangerSoft);
            return;
        }

        if (!excluded.Items.Cast<string>().Any(d => DistinguishedName.AreEqual(d, dn)))
        {
            excluded.Items.Add(dn);
        }

        excludedDn.Clear();
    }

    private void RemoveExcluded()
    {
        if (excluded.SelectedIndex >= 0)
        {
            excluded.Items.RemoveAt(excluded.SelectedIndex);
        }
    }

    private void Save()
    {
        // A procedure that cannot be read is not saved; one with problems is saved (and refused when it runs).
        if (!ValidateProcedures(out var creation, out var offboarding))
        {
            banner.Show("⚠  " + S("A procedure is not valid JSON; nothing was saved."), Theme.Danger, Theme.DangerSoft);
            return;
        }

        var customErrors = new List<string>();
        var custom = FromJson<List<Deckside.Core.Remote.CustomRemoteCommand>>(customJson.Text, customErrors, S("Custom commands"));
        if (custom is null)
        {
            customProblems.Text = string.Join(Environment.NewLine, customErrors);
            banner.Show("⚠  " + S("The custom commands are not valid JSON; nothing was saved."), Theme.Danger, Theme.DangerSoft);
            return;
        }

        var updated = App.Settings with
        {
            Language = language.SelectedIndex == 1 ? "es" : "en",
            Server = server.Text.Trim(),
            Port = (int)port.Value,
            UseLdaps = ldaps.Checked,
            Domain = domain.Text.Trim(),
            MasterOU = masterOu.Text.Trim(),
            UsersOU = usersOu.Text.Trim(),
            ComputersOU = computersOu.Text.Trim(),
            DisabledOU = disabledOu.Text.Trim(),
            IncludeSubOUs = subOus.Checked,
            RequireTicket = ticket.Checked,
            UserCreation = creation!,
            Remote = App.Settings.Remote with
            {
                ThrottleLimit = (int)throttle.Value,
                TimeoutSeconds = (int)remoteTimeout.Value,
                UseSsl = remoteSsl.Checked,
                Port = (int)remotePort.Value,
                RestartDelaySeconds = (int)restartDelay.Value,
                RestartMessage = restartMessage.Text.Trim(),
                AllowFreeCommand = allowFree.Checked,
                CustomCommands = custom,
            },
            Offboarding = offboarding!,
            Report = App.Settings.Report with
            {
                BaseOU = reportBase.Text.Trim(),
                ExcludedOUs = [.. excluded.Items.Cast<string>()],
                InactiveDays = (int)inactiveDays.Value,
                ExpiryWarningDays = (int)warningDays.Value,
                BadPasswordThreshold = (int)badPasswords.Value,
                MachinePasswordMaxDays = (int)machineDays.Value,
                PreciseDisableDate = preciseDate.Checked,
                UnsupportedOs = [.. unsupportedOs.Text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)],
            },
        };
        try
        {
            var result = App.Save(updated);
            Fill(App.Settings);
            ShowWarnings(result);
            banner.Show(result.Count == 0 ? "✓  " + S("Saved.") : "⚠  " + S("Saved, with warnings (see below)."),
                result.Count == 0 ? Theme.Success : Theme.WarningColor, result.Count == 0 ? Theme.SuccessSoft : Theme.WarningSoft);
            Shell.RefreshConnection();
            Shell.SetStatus(S("Settings saved."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            banner.Show("⚠  " + F("Could not save the settings: {0}", ex.Message), Theme.Danger, Theme.DangerSoft);
        }
    }

    private void ShowWarnings(IReadOnlyList<SettingsWarning> items)
    {
        warnings.Text = string.Join(Environment.NewLine, items.Select(w => "•  " + Messages.ForWarning(w)));
        warningsCard.Visible = items.Count > 0;
    }

    private async Task VerifyAsync()
    {
        var dn = masterOu.Text.Trim();
        if (!DistinguishedName.IsValid(dn))
        {
            banner.Show("⚠  " + S("The master OU is not a valid DN."), Theme.Danger, Theme.DangerSoft);
            return;
        }

        var directory = App.Directory;
        var result = await Shell.RunAsync(S("Checking the master OU..."), token =>
        {
            var found = directory.Get(dn, ["objectClass"]);
            var count = found is null ? 0 : directory.Search(dn, "(|(objectClass=user)(objectClass=group))", SearchDepth.Subtree, ["objectClass"], token).Count;
            return new Check(found is not null, count);
        });
        if (result is null || IsDisposed)
        {
            return;
        }

        var nc = directory.Info.DefaultNamingContext;
        var inDomain = nc.Length == 0 || DistinguishedName.AreEqual(dn, nc) || DistinguishedName.IsDescendantOf(dn, nc);
        if (!result.Exists || !inDomain)
        {
            banner.Show("⚠  " + Messages.ForCode(result.Exists ? "MASTER_OU_NOT_IN_DOMAIN" : "MASTER_OU_NOT_FOUND"), Theme.Danger, Theme.DangerSoft);
            return;
        }

        banner.Show("✓  " + F("The master OU exists in {0} and holds {1} users, computers and groups.", directory.Info.DomainDns, result.Count), Theme.Success, Theme.SuccessSoft);
        Shell.SetStatus(S("Master OU checked."));
    }

    private sealed record Check(bool Exists, int Count);
}
