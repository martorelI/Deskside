using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Deckside.Core.Directory;
using Deckside.Core.Health;
using Deckside.Core.Localization;
using Deckside.Core.Reports;
using Deckside.Core.Settings;
using Deckside.Directory;
using Deckside.Operations;
using Deckside.Reports;
using Deckside.Tests.Support;

namespace Deckside.Tests;

public class DomainReportTests
{
    public const string Archive = "OU=Archive," + TestDomain.UsersOu;

    private static string Ft(int daysAgo) => AdTime.ToFileTime(TestDomain.Now.AddDays(-daysAgo)).ToString(CultureInfo.InvariantCulture);

    private static string Gt(int daysAgo) => AdTime.ToGeneralizedTime(TestDomain.Now.AddDays(-daysAgo));

    private static string Meta(int daysAgo) =>
        "<DS_REPL_ATTR_META_DATA>\n\t<pszAttributeName>userAccountControl</pszAttributeName>\n\t<dwVersion>4</dwVersion>\n\t<ftimeLastOriginatingChange>" +
        TestDomain.Now.AddDays(-daysAgo).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) +
        "</ftimeLastOriginatingChange>\n\t<uuidLastOriginatingDsaInvocationID>00000000-0000-0000-0000-000000000000</uuidLastOriginatingDsaInvocationID>\n</DS_REPL_ATTR_META_DATA>\n";

    /// <summary>A domain with one example of every table, plus objects in an excluded OU (archive).</summary>
    internal static TestDomain Sample()
    {
        var d = new TestDomain();
        var u = TestDomain.UsersOu;
        d.AddUser(u, "U00001", "Ana", "Ok", extra: [("lastLogonTimestamp", Ft(2)), ("pwdLastSet", Ft(10)), ("msDS-UserPasswordExpiryTimeComputed", Ft(-80)), ("whenCreated", Gt(300))]);
        d.AddUser("OU=Sales," + u, "U00002", "Beto", "Gone", uac: 514, groups: [TestDomain.Group("GG-VPN"), TestDomain.Group("GG-Sales")],
            extra: [("whenChanged", Gt(3)), ("lastLogonTimestamp", Ft(40)), ("description", "Left 2026-10-22 | INC-9"), ("whenCreated", Gt(900)),
                    (ReplicationMetadata.Attribute, Meta(40))]);
        d.AddUser(u, "U00003", "Ceci", "Expired", extra: [("lastLogonTimestamp", Ft(1)), ("pwdLastSet", Ft(100)), ("msDS-UserPasswordExpiryTimeComputed", Ft(10)), ("whenCreated", Gt(300))]);
        d.AddUser(u, "U00004", "Dani", "Soon", extra: [("lastLogonTimestamp", Ft(1)), ("pwdLastSet", Ft(85)), ("msDS-UserPasswordExpiryTimeComputed", Ft(-5)), ("whenCreated", Gt(300)), ("department", "Finance")]);
        d.AddUser(u, "U00005", "Eli", "Idle", extra: [("lastLogonTimestamp", Ft(200)), ("pwdLastSet", Ft(200)), ("whenCreated", Gt(400))]);
        d.AddUser(u, "U00006", "Fer", "Never", extra: [("pwdLastSet", "0"), ("whenCreated", Gt(120))]);
        d.AddUser(u, "U00007", "Gil", "Locked", extra: [("lastLogonTimestamp", Ft(1)), ("pwdLastSet", Ft(5)), ("msDS-User-Account-Control-Computed", "16"), ("lockoutTime", Ft(0)), ("badPwdCount", "6"), ("whenCreated", Gt(30))]);
        d.AddUser(u, "svc-backup", "Backup", "Service", uac: 66048, extra: [("lastLogonTimestamp", Ft(1)), ("pwdLastSet", Ft(700)), ("description", "=cmd|' /C calc'!A0"), ("whenCreated", Gt(900))]);
        d.AddUser(u, "U00009", "Hugo", "Contract", extra: [("lastLogonTimestamp", Ft(1)), ("pwdLastSet", Ft(5)), ("accountExpires", Ft(-3)), ("whenCreated", Gt(60))]);
        // Archived accounts: disabled and with an expired password, but excluded.
        d.AddUser(Archive, "U00010", "Ivan", "Leave", uac: 514, extra: [("pwdLastSet", Ft(300)), ("msDS-UserPasswordExpiryTimeComputed", Ft(200)), ("whenCreated", Gt(900))]);
        d.AddUser("OU=Deep," + Archive, "U00011", "Juan", "Leave", uac: 514, extra: [("whenCreated", Gt(900))]);

        var c = TestDomain.ComputersOu;
        d.AddComputer(c, "PC00001", ("lastLogonTimestamp", Ft(2)), ("pwdLastSet", Ft(10)), ("operatingSystem", "Windows 11 Pro"), ("whenCreated", Gt(300)));
        d.AddComputer(c, "PC00002", ("lastLogonTimestamp", Ft(150)), ("pwdLastSet", Ft(150)), ("operatingSystem", "Windows 10 Pro"), ("whenCreated", Gt(900)));
        d.AddComputer(c, "PC00003", ("lastLogonTimestamp", Ft(5)), ("pwdLastSet", Ft(5)), ("operatingSystem", "Windows 7 Professional"), ("operatingSystemVersion", "6.1 (7601)"), ("whenCreated", Gt(2000)));
        d.AddComputer(c, "PC00004", ("userAccountControl", "4098"), ("whenChanged", Gt(12)), ("whenCreated", Gt(2000)));
        return d;
    }

    private static readonly ReportScope Scope = new(TestDomain.Root, [Archive]);

    private static DomainReport Build(TestDomain d, IReadOnlyDictionary<string, DateTimeOffset>? since = null) =>
        DomainReportBuilder.Build(d.Objects, d.Objects, Scope, new ReportSettings(), since ?? new Dictionary<string, DateTimeOffset>(), TestDomain.Clock, new Translator("en"), "10.0.0.10", "EXAMPLE\\operator1");

    private static List<string> Accounts(ReportTable table, int column = 1) => [.. table.Rows.Select(r => (string)r[column]!)];

    [Fact]
    public void Disabled_users_and_computers_without_the_excluded_ous()
    {
        var report = Build(Sample());
        var disabled = report.Table(ReportCodes.Disabled);
        Assert.Equal(["U00002", "PC00004$"], Accounts(disabled, 2));
        Assert.Equal(2, report.ExcludedObjects);
        var beto = disabled.Rows[0];
        Assert.Equal("Sales", beto[3]);                   // immediate OU, as Get-ImmediateOU
        Assert.Equal(TestDomain.Now.AddDays(-3), beto[4]); // without metadata: whenChanged
        Assert.Equal(2, beto[8]);                          // still in two groups
    }

    [Fact]
    public void Disabled_since_comes_from_the_metadata_when_read()
    {
        var d = Sample();
        var beto = d.Get("U00002");
        var report = Build(d, new Dictionary<string, DateTimeOffset> { [beto.Dn] = TestDomain.Now.AddDays(-40) });
        var row = report.Table(ReportCodes.Disabled).Rows[0];
        Assert.Equal(TestDomain.Now.AddDays(-40), row[4]);
        Assert.Equal(40, row[5]);
    }

    [Fact]
    public void Every_table()
    {
        var r = Build(Sample());
        Assert.Equal(["U00003"], Accounts(r.Table(ReportCodes.PasswordExpired)));
        Assert.Equal(["U00004"], Accounts(r.Table(ReportCodes.PasswordExpiring)));
        Assert.Equal(["U00005", "U00006"], Accounts(r.Table(ReportCodes.InactiveUsers)));
        Assert.Equal(true, r.Table(ReportCodes.InactiveUsers).Rows[1][5]); // never logged on
        Assert.Equal(["PC00002"], [.. r.Table(ReportCodes.InactiveComputers).Rows.Select(x => (string)x[0]!)]);
        Assert.Equal(["U00007"], Accounts(r.Table(ReportCodes.LockedOut)));
        Assert.Equal(["svc-backup"], Accounts(r.Table(ReportCodes.PasswordExceptions)));
        Assert.Equal(["U00009"], Accounts(r.Table(ReportCodes.AccountExpiry)));
        Assert.Equal(["PC00003"], [.. r.Table(ReportCodes.UnsupportedOs).Rows.Select(x => (string)x[0]!)]);
        Assert.Equal(9, r.UsersRead);
        Assert.Equal(4, r.ComputersRead);
    }

    [Fact]
    public void Snapshot_of_the_report()
    {
        var r = Build(Sample());
        var sb = new StringBuilder();
        sb.Append("Base: ").Append(r.BaseOu).Append('\n').Append("Excluded: ").Append(string.Join("; ", r.ExcludedOus)).Append('\n');
        foreach (var table in r.Tables)
        {
            sb.Append('\n').Append("## ").Append(table.Code).Append(" (").Append(table.Count.ToString(CultureInfo.InvariantCulture)).Append(") ").Append(table.Title).Append('\n');
            sb.Append(string.Join(" | ", table.Columns.Select(c => c.Title))).Append('\n');
            foreach (var row in table.Rows)
            {
                // Dates in UTC so the snapshot does not depend on the time zone of the machine.
                sb.Append(string.Join(" | ", row.Select(v => v is DateTimeOffset d ? d.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : ReportExport.Text(v, ColumnKind.Text, new Translator("en"))))).Append('\n');
            }
        }

        Snapshot.Match("report.domain.txt", sb.ToString());
    }

    [Fact]
    public void Scope_and_immediate_ou()
    {
        Assert.True(Scope.IsExcluded("CN=x," + Archive));
        Assert.True(Scope.IsExcluded("CN=x,OU=Deep," + Archive));
        Assert.False(Scope.IsExcluded("CN=x,OU=Archive2," + TestDomain.UsersOu));
        Assert.Equal("Sales", HealthRules.ImmediateContainer("CN=a,OU=Sales,OU=Staff,DC=example,DC=local"));
        Assert.Equal("Computers", HealthRules.ImmediateContainer("CN=PC1,CN=Computers,DC=example,DC=local"));
        Assert.Equal("", HealthRules.ImmediateContainer("CN=x,DC=example,DC=local"));
        var s = ReportScope.From(TestDomain.Settings);
        Assert.Equal(TestDomain.Root, s.BaseOu); // empty base = master OU
        Assert.Equal("OU=Other,DC=example,DC=local", ReportScope.From(TestDomain.Settings with { Report = new ReportSettings { BaseOU = "OU=Other,DC=example,DC=local" } }).BaseOu);
    }

    [Fact]
    public void Replication_metadata()
    {
        var values = new[]
        {
            "<DS_REPL_ATTR_META_DATA><pszAttributeName>description</pszAttributeName><ftimeLastOriginatingChange>2026-11-01T10:00:00Z</ftimeLastOriginatingChange></DS_REPL_ATTR_META_DATA>",
            Meta(40),
        };
        Assert.Equal(TestDomain.Now.AddDays(-40), ReplicationMetadata.LastChange(values, "userAccountControl"));
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero), ReplicationMetadata.LastChange(values, "DESCRIPTION"));
        Assert.Null(ReplicationMetadata.LastChange(values, "mail"));
        Assert.Null(ReplicationMetadata.LastChange(["<pszAttributeName>userAccountControl</pszAttributeName><ftimeLastOriginatingChange>1601-01-01T00:00:00Z</ftimeLastOriginatingChange>"], "userAccountControl"));
    }
}

public class DomainReportOperationTests
{
    [Fact]
    public void Reads_through_the_directory_and_uses_the_metadata_of_disabled_objects()
    {
        var d = DomainReportTests.Sample();
        var directory = new RecordingDirectory(d);
        var settings = TestDomain.Settings with { Report = new ReportSettings { ExcludedOUs = [DomainReportTests.Archive] } };
        var status = new List<string>();
        var report = DomainReportOperation.Run(directory, settings, TestDomain.Clock, new Translator("en"), status.Add, CancellationToken.None);
        var beto = report.Table(ReportCodes.Disabled).Rows.Single(r => (string)r[2]! == "U00002");
        Assert.Equal(TestDomain.Now.AddDays(-40), beto[4]);
        Assert.Empty(directory.Writes);
        Assert.Contains(status, s => s.StartsWith("Reading users", StringComparison.Ordinal));
        Assert.Equal("10.0.0.10 (dc01.example.local)", report.Server);
        Assert.Equal("EXAMPLE\\operator1", report.Operator);
    }

    [Fact]
    public void Without_base_ou_it_refuses()
    {
        var ex = Assert.Throws<DirectoryException>(() => DomainReportOperation.Run(new RecordingDirectory(new TestDomain()), TestDomain.Settings with { MasterOU = "" },
            TestDomain.Clock, new Translator("en"), null, CancellationToken.None));
        Assert.Equal("REPORT_BASE_NOT_CONFIGURED", ex.Code);
    }

    [Fact]
    public void Precise_date_can_be_turned_off()
    {
        var directory = new RecordingDirectory(DomainReportTests.Sample());
        var settings = TestDomain.Settings with { Report = new ReportSettings { PreciseDisableDate = false } };
        var report = DomainReportOperation.Run(directory, settings, TestDomain.Clock, new Translator("en"), null, CancellationToken.None);
        var beto = report.Table(ReportCodes.Disabled).Rows.Single(r => (string)r[2]! == "U00002");
        Assert.Equal(TestDomain.Now.AddDays(-3), beto[4]);
    }
}

public class ReportExportTests
{
    private static DomainReport Report() =>
        DomainReportBuilder.Build(DomainReportTests.Sample().Objects, DomainReportTests.Sample().Objects, new ReportScope(TestDomain.Root, [DomainReportTests.Archive]),
            new ReportSettings(), new Dictionary<string, DateTimeOffset>(), TestDomain.Clock, new Translator("en"), "10.0.0.10", "EXAMPLE\\operator1");

    [Fact]
    public void Excel_has_summary_and_one_sheet_per_table_with_typed_values()
    {
        var report = Report();
        var path = Path.Combine(Path.GetTempPath(), "deckside-test-" + Guid.NewGuid().ToString("N") + ".xlsx");
        try
        {
            ReportExport.WriteExcel(report, path, new Translator("en"));
            using var book = new XLWorkbook(path);
            Assert.Equal(1 + report.Tables.Count, book.Worksheets.Count);
            Assert.Equal("Summary", book.Worksheet(1).Name);
            var disabled = book.Worksheet(2);
            Assert.Equal("Disabled users and computers", disabled.Name);
            Assert.Equal("Type", disabled.Cell(1, 1).GetString());
            Assert.True(disabled.Cell(2, 5).DataType == XLDataType.DateTime);
            Assert.True(disabled.Cell(2, 6).DataType == XLDataType.Number);
            Assert.True(disabled.AutoFilter.IsEnabled);
            Assert.Equal(1, disabled.SheetView.SplitRow);

            // A description that looks like a formula stays text.
            var exceptions = book.Worksheets.First(w => w.Name.StartsWith("Password policy", StringComparison.Ordinal));
            var cell = exceptions.Cell(2, 9);
            Assert.False(cell.HasFormula);
            Assert.Equal("=cmd|' /C calc'!A0", cell.GetString());
            Assert.True(book.Worksheets.All(w => w.Name.Length <= 31));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Csv_files_quote_and_neutralize_formulas()
    {
        var folder = Path.Combine(Path.GetTempPath(), "deckside-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = ReportExport.WriteCsv(Report(), folder, new Translator("en"));
            Assert.Equal(9, files.Count);
            var bytes = File.ReadAllBytes(Path.Combine(folder, "password_exceptions.csv"));
            Assert.Equal([0xEF, 0xBB, 0xBF], bytes[..3]); // BOM: Excel reads the accents
            var text = File.ReadAllText(Path.Combine(folder, "password_exceptions.csv"));
            Assert.Contains("'=cmd|' /C calc'!A0", text, StringComparison.Ordinal);
        }
        finally
        {
            if (System.IO.Directory.Exists(folder))
            {
                System.IO.Directory.Delete(folder, true);
            }
        }

        Assert.Equal("\"a,b\"", ReportExport.Csv("a,b"));
        Assert.Equal("\"say \"\"hi\"\"\"", ReportExport.Csv("say \"hi\""));
        Assert.Equal("'+1", ReportExport.Csv("+1"));
        Assert.Equal("'-x", ReportExport.Csv("-x"));
        Assert.Equal("ok", ReportExport.Csv("ok"));
    }

    [Fact]
    public void Sheet_names_are_valid_and_unique()
    {
        Assert.Equal("a-b-c", ReportExport.SheetName("a/b:c", []));
        Assert.Equal(31, ReportExport.SheetName(new string('x', 40), []).Length);
        Assert.Equal("Summary 2", ReportExport.SheetName("Summary", ["summary"]));
    }

    [Fact]
    public void Base_name_uses_the_generation_time() =>
        Assert.StartsWith("Deckside-Report_2026112", ReportExport.BaseName(Report()), StringComparison.Ordinal);
}
