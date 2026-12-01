using Deckside.Core.Directory;
using Deckside.Core.Health;
using Deckside.Core.Localization;
using Deckside.Core.Settings;
using Deckside.Core.Time;

namespace Deckside.Core.Reports;

public enum ColumnKind
{
    Text,
    Number,
    Date,
    DateTime,
    YesNo,
}

/// <summary>A column of a report table. <see cref="Title"/> is already translated.</summary>
public sealed record ReportColumn(string Key, string Title, ColumnKind Kind);

/// <summary>
/// One table of the report (screen, Excel sheet, CSV file). Values are typed: <c>string</c>, <c>int</c>,
/// <c>DateTimeOffset?</c> (UTC) or <c>bool</c>, matching <see cref="ReportColumn.Kind"/>.
/// </summary>
public sealed record ReportTable(string Code, string Title, string Description, IReadOnlyList<ReportColumn> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows)
{
    public int Count => Rows.Count;
}

/// <summary>The domain hygiene report: what was read, from where, and the tables.</summary>
public sealed record DomainReport
{
    public required DateTimeOffset GeneratedUtc { get; init; }

    public required string BaseOu { get; init; }

    public IReadOnlyList<string> ExcludedOus { get; init; } = [];

    public string Server { get; init; } = "";

    public string Operator { get; init; } = "";

    public int UsersRead { get; init; }

    public int ComputersRead { get; init; }

    /// <summary>Objects left out because they are inside an excluded OU.</summary>
    public int ExcludedObjects { get; init; }

    public IReadOnlyList<ReportTable> Tables { get; init; } = [];

    public ReportTable Table(string code) => Tables.First(t => t.Code == code);
}

/// <summary>Codes of the report tables (English; files and tests use them).</summary>
public static class ReportCodes
{
    public const string Disabled = "DISABLED";
    public const string PasswordExpired = "PASSWORD_EXPIRED";
    public const string PasswordExpiring = "PASSWORD_EXPIRING";
    public const string InactiveUsers = "INACTIVE_USERS";
    public const string InactiveComputers = "INACTIVE_COMPUTERS";
    public const string LockedOut = "LOCKED_OUT";
    public const string PasswordExceptions = "PASSWORD_EXCEPTIONS";
    public const string AccountExpiry = "ACCOUNT_EXPIRY";
    public const string UnsupportedOs = "UNSUPPORTED_OS";
}

/// <summary>Base OU and excluded OUs of a report (the PowerShell "-SearchBase" and "-notlike" equivalents).</summary>
public sealed class ReportScope
{
    public ReportScope(string baseOu, IEnumerable<string> excludedOus)
    {
        BaseOu = baseOu;
        ExcludedOus = [.. excludedOus.Where(DistinguishedName.IsValid).Select(DistinguishedName.Normalize).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public static ReportScope From(AppSettings s) =>
        new(s.Report.BaseOU.Length > 0 ? s.Report.BaseOU : s.MasterOU, s.Report.ExcludedOUs);

    public string BaseOu { get; }

    public IReadOnlyList<string> ExcludedOus { get; }

    public bool IsConfigured => DistinguishedName.IsValid(BaseOu);

    /// <summary>True when the object is inside one of the excluded OUs (at any depth).</summary>
    public bool IsExcluded(string dn) =>
        ExcludedOus.Any(ou => DistinguishedName.AreEqual(dn, ou) || DistinguishedName.IsDescendantOf(dn, ou));
}

public static class DomainReportBuilder
{
    /// <param name="users">Users read under the base OU with <see cref="HealthRules.Attributes"/>.</param>
    /// <param name="computers">Computers read under the base OU.</param>
    /// <param name="disabledSince">Last change of userAccountControl per DN (replication metadata), when it was read.</param>
    public static DomainReport Build(
        IEnumerable<DirectoryObject> users,
        IEnumerable<DirectoryObject> computers,
        ReportScope scope,
        ReportSettings rules,
        IReadOnlyDictionary<string, DateTimeOffset> disabledSince,
        IClock clock,
        Translator t,
        string server = "",
        string @operator = "")
    {
        var now = clock.UtcNow;
        var excluded = 0;
        List<HealthRow> Rows(IEnumerable<DirectoryObject> objects, bool wantComputers)
        {
            var rows = new List<HealthRow>();
            foreach (var o in objects.Where(o => wantComputers ? o.IsComputer : o.IsUser))
            {
                if (scope.IsExcluded(o.Dn))
                {
                    excluded++;
                    continue;
                }

                rows.Add(HealthRules.Evaluate(o, rules, clock));
            }

            return [.. rows.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.SamAccountName, StringComparer.OrdinalIgnoreCase)];
        }

        var u = Rows(users, wantComputers: false);
        var c = Rows(computers, wantComputers: true);
        DateTimeOffset? Since(HealthRow r) => disabledSince.TryGetValue(r.Dn, out var d) ? d : r.WhenChanged;
        int? DaysSince(DateTimeOffset? d) => d is null ? null : (int)Math.Floor((now - d.Value).TotalDays);
        int? DaysUntil(DateTimeOffset? d) => d is null ? null : (int)Math.Ceiling((d.Value - now).TotalDays);
        string Kind(HealthRow r) => r.Kind == HealthObjectKind.User ? t.T("User") : t.T("Computer");

        ReportColumn Col(string key, string title, ColumnKind kind = ColumnKind.Text) => new(key, title, kind);
        var name = Col("name", t.T("Name"));
        var account = Col("sam", "sAMAccountName");
        var ou = Col("ou", "OU");
        var location = Col("location", t.T("Location"));
        var lastLogon = Col("lastLogon", t.T("Last logon"), ColumnKind.DateTime);

        var tables = new List<ReportTable>
        {
            new(ReportCodes.Disabled, t.T("Disabled users and computers"),
                t.T("\"Disabled since\" is the last change of userAccountControl (replication metadata) or, if it could not be read, whenChanged."),
                [Col("type", t.T("Type")), name, account, ou, Col("since", t.T("Disabled since"), ColumnKind.DateTime), Col("days", t.T("Days disabled"), ColumnKind.Number),
                 Col("changed", "whenChanged", ColumnKind.DateTime), lastLogon, Col("groups", t.T("Groups"), ColumnKind.Number), Col("description", t.T("Description")), location],
                [.. u.Concat(c).Where(r => !r.Enabled).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(r => (IReadOnlyList<object?>)[Kind(r), r.Name, r.SamAccountName, r.Ou, Since(r), DaysSince(Since(r)), r.WhenChanged, r.LastLogon, r.GroupCount, r.Description, r.Location])]),

            new(ReportCodes.PasswordExpired, t.T("Users with expired password"),
                t.T("Expiry from msDS-UserPasswordExpiryTimeComputed (it honors fine-grained password policies). Includes disabled users."),
                [name, account, ou, Col("expired", t.T("Expired on"), ColumnKind.DateTime), Col("days", t.T("Days expired"), ColumnKind.Number),
                 Col("pwdLastSet", t.T("Password last set"), ColumnKind.DateTime), lastLogon, Col("enabled", t.T("Enabled"), ColumnKind.YesNo), location],
                [.. u.Where(r => r.Findings.Contains(HealthCodes.PasswordExpired))
                    .Select(r => (IReadOnlyList<object?>)[r.Name, r.SamAccountName, r.Ou, r.PasswordExpires, DaysSince(r.PasswordExpires), r.PasswordLastSet, r.LastLogon, r.Enabled, r.Location])]),

            new(ReportCodes.PasswordExpiring, t.T("Passwords about to expire"),
                t.T("Enabled users whose password expires within the warning days of the settings."),
                [name, account, ou, Col("expires", t.T("Expires on"), ColumnKind.DateTime), Col("days", t.T("Days left"), ColumnKind.Number), lastLogon, Col("department", t.T("Department")), location],
                [.. u.Where(r => r.Enabled && r.Findings.Contains(HealthCodes.PasswordExpiring))
                    .Select(r => (IReadOnlyList<object?>)[r.Name, r.SamAccountName, r.Ou, r.PasswordExpires, DaysUntil(r.PasswordExpires), r.LastLogon, r.Department, r.Location])]),

            new(ReportCodes.InactiveUsers, t.T("Inactive users"),
                t.T("Enabled users without logon for the inactive days of the settings, or that never logged on and were created before that. lastLogonTimestamp can be up to 14 days late."),
                [name, account, ou, lastLogon, Col("days", t.T("Days inactive"), ColumnKind.Number), Col("never", t.T("Never logged on"), ColumnKind.YesNo),
                 Col("created", t.T("Created"), ColumnKind.DateTime), Col("pwdLastSet", t.T("Password last set"), ColumnKind.DateTime), Col("department", t.T("Department")), location],
                [.. u.Where(r => r.Enabled && r.Findings.Contains(HealthCodes.Inactive))
                    .Select(r => (IReadOnlyList<object?>)[r.Name, r.SamAccountName, r.Ou, r.LastLogon, r.DaysSinceLogon ?? DaysSince(r.WhenCreated), r.LastLogon is null, r.WhenCreated, r.PasswordLastSet, r.Department, r.Location])]),

            new(ReportCodes.InactiveComputers, t.T("Inactive computers"),
                t.T("Enabled computers without logon for the inactive days of the settings. An old machine password usually means the computer is gone."),
                [name, ou, Col("os", t.T("Operating system")), lastLogon, Col("days", t.T("Days inactive"), ColumnKind.Number),
                 Col("pwdAge", t.T("Machine password age (days)"), ColumnKind.Number), Col("created", t.T("Created"), ColumnKind.DateTime), location],
                [.. c.Where(r => r.Enabled && r.Findings.Contains(HealthCodes.Inactive))
                    .Select(r => (IReadOnlyList<object?>)[r.Name, r.Ou, r.OperatingSystem, r.LastLogon, r.DaysSinceLogon ?? DaysSince(r.WhenCreated), r.PasswordAgeDays, r.WhenCreated, r.Location])]),

            new(ReportCodes.LockedOut, t.T("Locked out or with bad passwords"),
                t.T("badPwdCount is kept per domain controller and is not replicated: the value is the one of the DC that was asked."),
                [name, account, ou, Col("locked", t.T("Locked out"), ColumnKind.YesNo), Col("lockout", t.T("Locked since"), ColumnKind.DateTime),
                 Col("bad", t.T("Bad attempts"), ColumnKind.Number), Col("badTime", t.T("Last bad password"), ColumnKind.DateTime), location],
                [.. u.Where(r => r.Findings.Contains(HealthCodes.LockedOut) || r.Findings.Contains(HealthCodes.BadPasswords))
                    .Select(r => (IReadOnlyList<object?>)[r.Name, r.SamAccountName, r.Ou, r.LockedOut, r.LockedOut ? r.LockoutTime : null, r.BadPasswordCount, r.BadPasswordTime, r.Location])]),

            new(ReportCodes.PasswordExceptions, t.T("Password policy exceptions"),
                t.T("Enabled users whose password never expires or is not required. Service accounts usually appear here: check that each one is intended."),
                [name, account, ou, Col("never", t.T("Never expires"), ColumnKind.YesNo), Col("notRequired", t.T("Not required"), ColumnKind.YesNo),
                 Col("pwdLastSet", t.T("Password last set"), ColumnKind.DateTime), Col("pwdAge", t.T("Password age (days)"), ColumnKind.Number), lastLogon, Col("description", t.T("Description")), location],
                [.. u.Where(r => r.Enabled && (r.PasswordNeverExpires || r.PasswordNotRequired))
                    .Select(r => (IReadOnlyList<object?>)[r.Name, r.SamAccountName, r.Ou, r.PasswordNeverExpires, r.PasswordNotRequired, r.PasswordLastSet, r.PasswordAgeDays, r.LastLogon, r.Description, r.Location])]),

            new(ReportCodes.AccountExpiry, t.T("Expired or expiring accounts"),
                t.T("Users whose account end date (accountExpires) has passed or falls within the warning days."),
                [name, account, ou, Col("expires", t.T("Account expires"), ColumnKind.DateTime), Col("days", t.T("Days left"), ColumnKind.Number),
                 Col("enabled", t.T("Enabled"), ColumnKind.YesNo), lastLogon, location],
                [.. u.Where(r => r.Findings.Contains(HealthCodes.AccountExpired) || r.Findings.Contains(HealthCodes.AccountExpiring))
                    .Select(r => (IReadOnlyList<object?>)[r.Name, r.SamAccountName, r.Ou, r.AccountExpires, DaysUntil(r.AccountExpires), r.Enabled, r.LastLogon, r.Location])]),

            new(ReportCodes.UnsupportedOs, t.T("Unsupported operating systems"),
                t.T("Enabled computers whose operating system contains one of the texts of the settings."),
                [name, ou, Col("os", t.T("Operating system")), Col("version", t.T("Version")), lastLogon, location],
                [.. c.Where(r => r.Enabled && rules.UnsupportedOs.Any(p => r.OperatingSystem.Contains(p, StringComparison.OrdinalIgnoreCase)))
                    .Select(r => (IReadOnlyList<object?>)[r.Name, r.Ou, r.OperatingSystem, r.OperatingSystemVersion, r.LastLogon, r.Location])]),
        };

        return new DomainReport
        {
            GeneratedUtc = now,
            BaseOu = scope.BaseOu,
            ExcludedOus = scope.ExcludedOus,
            Server = server,
            Operator = @operator,
            UsersRead = u.Count,
            ComputersRead = c.Count,
            ExcludedObjects = excluded,
            Tables = tables,
        };
    }
}
