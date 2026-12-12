using System.Globalization;
using Deckside.Core.Directory;
using Deckside.Core.Expressions;
using Deckside.Core.Localization;
using Deckside.Core.Plans;
using Deckside.Core.Procedures;
using Deckside.Core.Settings;
using Deckside.Core.Text;
using Deckside.Directory;
using Deckside.Operations;
using Deckside.Tests.Support;

namespace Deckside.Tests;

public class ExpressionTests
{
    private static string Eval(string text, params (string Key, string Value)[] fields)
    {
        var c = new ProcedureContext(CultureInfo.GetCultureInfo("es-MX"), TestDomain.Now);
        foreach (var (k, v) in fields)
        {
            c.WithField(k, v);
        }

        c.WithReference("sam", "U81007").WithAttributes(a => a == "title" ? "1234 - Analyst" : null);
        return Expression.Parse(text).Evaluate(c);
    }

    [Theory]
    [InlineData("upper(proper(surname)) + \" \" + proper(trim(given))", "PÉREZ GARCÍA José Luis")]
    [InlineData("proper(nospaces(noaccents(given))) + '.' + proper(nospaces(noaccents(surname))) + \"@example.com\"", "Joseluis.Perezgarcia@example.com")]
    [InlineData("lower(first(given)) + \".\" + lower(alnum(noaccents(surname)))", "josé.perezgarcia")]
    [InlineData("initial(given) + left(upper(surname), 3) + right($sam, 3)", "jPÉR007")]
    [InlineData("pad(\"7\", 3, \"0\")", "007")]
    [InlineData("ifempty(missing, \"none\") + ifnotempty(given, \"!\")", "none!")]
    [InlineData("replace(\"a-b-c\", \"-\", \"\")", "abc")]
    [InlineData("match(attr(\"title\"), \"^\\\\s*(\\\\d+)\", 1)", "1234")]
    [InlineData("join(\"-\", match(attr(\"title\"), \"^(\\\\d+)\", 1), \"DISABLED\")", "1234-DISABLED")]
    [InlineData("join(\"-\", match(attr(\"nothing\"), \"^(\\\\d+)\", 1), \"DISABLED\")", "DISABLED")]
    [InlineData("date(\"yyyy-MM-dd\", \"+1M\")", "2026-12-24")]
    [InlineData("date(\"MMM d, yyyy\", \"\", \"en-US\")", "Nov 24, 2026")]
    [InlineData("'it''s' + \" \\\"ok\\\"\"", "it's \"ok\"")]
    public void Functions(string expression, string expected) =>
        Assert.Equal(expected, Eval(expression, ("given", " josé  luis "), ("surname", "pérez garcía")));

    [Fact]
    public void Proper_noaccents_of_the_original_script()
    {
        // As in the original script: Title Case of the lower-cased text, without accents and spaces.
        Assert.Equal("Jose.Delapena@example.com",
            Eval("proper(nospaces(noaccents(given))) + \".\" + proper(nospaces(noaccents(surname))) + \"@example.com\"", ("given", "JOSÉ"), ("surname", "de la peña")));
    }

    [Theory]
    [InlineData("upper(", "incomplete")]
    [InlineData("nope(x)", "Unknown function")]
    [InlineData("upper(a, b)", "takes 1")]
    [InlineData("\"open", "Unclosed")]
    [InlineData("a b", "Unexpected")]
    [InlineData("replace(x, \"(\", \"\")", "Invalid regular expression")]
    public void Errors(string expression, string message)
    {
        Assert.False(Expression.TryParse(expression, out _, out var error));
        Assert.Contains(message, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Fields_references_and_attribute_names()
    {
        var e = Expression.Parse("upper(surname) + $mail + attr(\"title\") + given");
        Assert.Equal(["given", "surname"], e.Fields.Order());
        Assert.Equal(["mail"], e.References);
        Assert.Equal(["title"], e.AttributeNames);
    }

    [Fact]
    public void Bad_runtime_arguments()
    {
        Assert.Throws<ExpressionException>(() => Eval("left(given, \"x\")", ("given", "a")));
        Assert.Throws<ExpressionException>(() => Eval("date(\"yyyy\", \"+1q\")"));
    }
}

/// <summary>A generic procedure shaped like a real one: two account patterns, typed fields, constants, namesake checks.</summary>
public class UserCreationProcedureTests
{
    internal static UserCreationSettings Procedure() => new()
    {
        Culture = "es-MX",
        Fields =
        [
            new() { Key = "given", Label = "Given name", Required = true },
            new() { Key = "surname", Label = "Surname", Required = true },
            new() { Key = "title", Label = "Title", Required = true },
            new() { Key = "office", Label = "Office", Required = true },
            new() { Key = "department", Label = "Department", Required = true },
            new() { Key = "employeeNumber", Label = "Employee number", Required = true, Pattern = @"^\d+$", PatternMessage = "Digits only", UniqueAttribute = "employeeNumber" },
        ],
        AccountPatterns = [new() { Label = "81", Pattern = "U81{seq:3}" }, new() { Label = "89", Pattern = "U89{seq:3}" }],
        Cn = new() { Name = "cn", Value = "$displayName", Unique = Uniqueness.Error },
        Attributes =
        [
            new() { Name = "givenName", Value = "proper(lower(trim(given)))" },
            new() { Name = "sn", Value = "upper(trim(surname))" },
            new() { Name = "displayName", Value = "$sn + \" \" + $givenName", Unique = Uniqueness.Error },
            new() { Name = "mail", Value = "proper(nospaces(noaccents($givenName))) + \".\" + proper(nospaces(noaccents($sn))) + \"@example.com\"", Unique = Uniqueness.Error },
            new() { Name = "userPrincipalName", Value = "$mail", Unique = Uniqueness.Error },
            new() { Name = "title", Value = "trim(title)" },
            new() { Name = "physicalDeliveryOfficeName", Value = "trim(office)" },
            new() { Name = "department", Value = "trim(department)" },
            new() { Name = "employeeNumber", Value = "employeeNumber" },
            new() { Name = "l", Value = "\"Example City\"" },
            new() { Name = "company", Value = "\"Example Corp\"" },
            new() { Name = "description", Value = "\"Created by Deckside\"" },
            new() { Name = "c", Value = "\"MX\"" },
            new() { Name = "co", Value = "\"Mexico\"" },
            new() { Name = "countryCode", Value = "\"484\"" },
        ],
        TypedPassword = true,
        MustChangePassword = true,
        ProtectFromDeletion = true,
    };

    internal static TestDomain Domain()
    {
        var d = TestDomain.Standard();
        d.AddUser(TestDomain.UsersOu, "U81041", "Sara", "Luna", extra: [("employeeNumber", "5001")]);
        d.AddUser("OU=Other," + TestDomain.Base, "U81050", "Raul", "Mar");
        d.AddUser(TestDomain.UsersOu, "U89009", "Teo", "Rio");
        d.AddUser(TestDomain.UsersOu, "U810077", "Long", "Name"); // 4 digits: not part of the 3-digit sequence
        d.AddUser(TestDomain.UsersOu, "U00090", "Nora", "Paz", extra: [("displayName", "PAZ Nora"), ("mail", "Nora.Paz@example.com")]);
        return d;
    }

    internal static UserCreationRequest Request(string given = "josé luis", string surname = "pérez garcía", string pattern = "81", string employee = "7001") => new()
    {
        Fields = new Dictionary<string, string>
        {
            ["given"] = given, ["surname"] = surname, ["title"] = "Analyst", ["office"] = "North", ["department"] = "Finance", ["employeeNumber"] = employee,
        },
        AccountPattern = pattern,
        Ticket = "INC-1",
    };

    private static UserCreationPlan Plan(TestDomain d, UserCreationRequest r, AppSettings? s = null)
    {
        var settings = s ?? TestDomain.Settings with { UserCreation = Procedure() };
        var p = settings.UserCreation.AccountPatterns.First(a => a.Label == r.AccountPattern);
        var prefix = SequencePatternPrefix(p.Pattern);
        return UserCreationProcedure.Plan(settings.UserCreation, r, d.SamNames(prefix), d.Context(settings));
    }

    private static string SequencePatternPrefix(string pattern) => Deckside.Core.Naming.SequencePattern.Parse(pattern).Prefix;

    [Fact]
    public void Builds_every_attribute_from_the_expressions()
    {
        var plan = Plan(Domain(), Request());
        Assert.True(plan.CanExecute, string.Join("\n", plan.Issues));
        Assert.Equal("U81051", plan.SamAccountName); // highest of the 81 pattern in the whole domain, 4-digit one ignored
        Assert.Equal("José Luis", plan.Value("givenName"));
        Assert.Equal("PÉREZ GARCÍA", plan.Value("sn"));
        Assert.Equal("PÉREZ GARCÍA José Luis", plan.Value("displayName"));
        Assert.Equal("Joseluis.Perezgarcia@example.com", plan.Value("mail"));
        Assert.Equal(plan.Value("mail"), plan.Value("userPrincipalName"));
        Assert.Equal("484", plan.Value("countryCode"));
        Assert.Equal("CN=PÉREZ GARCÍA José Luis," + TestDomain.UsersOu, plan.Dn);
        Assert.True(plan.ProtectFromDeletion);
        Snapshot.Match("plan.user-procedure.txt", PlanText.Render(plan, new Translator("en")));
    }

    [Fact]
    public void Other_pattern_and_manual_account()
    {
        Assert.Equal("U89010", Plan(Domain(), Request(pattern: "89")).SamAccountName);
        var manual = Plan(Domain(), Request() with { ManualAccount = "u81041" });
        Assert.Contains(manual.Issues, i => i.Code == "SAM_TAKEN");
        var free = Plan(Domain(), Request() with { ManualAccount = "x777" });
        Assert.Equal("X777", free.SamAccountName);
        Assert.True(free.CanExecute);
    }

    [Fact]
    public void Namesakes_and_field_rules_stop_the_plan()
    {
        var d = Domain();
        var namesake = Plan(d, Request("nora", "paz"));
        Assert.Equal(2, namesake.Issues.Count(i => i.Code == "VALUE_TAKEN")); // displayName and mail
        Assert.False(namesake.CanExecute);
        Assert.Contains(Plan(d, Request(employee: "5001")).Issues, i => i.Code == "FIELD_TAKEN");
        Assert.Contains(Plan(d, Request(employee: "70A1")).Issues, i => i.Code == "FIELD_INVALID" && i.Message.Contains("Digits only", StringComparison.Ordinal));
        Assert.Contains(Plan(d, Request(given: " ")).Issues, i => i.Code == "FIELD_REQUIRED");
    }

    [Fact]
    public void Fallbacks_with_numbers()
    {
        var p = Procedure() with
        {
            Attributes = [.. Procedure().Attributes.Select(a => a.Name == "mail"
                ? a with { Fallbacks = ["proper(nospaces(noaccents($givenName))) + \".\" + proper(nospaces(noaccents($sn))) + $n + \"@example.com\""] }
                : a.Name == "displayName" ? a with { Unique = Uniqueness.Warn } : a)],
            Cn = new() { Name = "cn", Value = "$displayName", Unique = Uniqueness.Error, Fallbacks = ["$displayName + \" (\" + $sam + \")\""] },
        };
        var plan = Plan(Domain(), Request("nora", "paz"), TestDomain.Settings with { UserCreation = p });
        Assert.True(plan.CanExecute, string.Join("\n", plan.Issues));
        Assert.Equal("Nora.Paz2@example.com", plan.Value("mail"));
        Assert.Contains(plan.Issues, i => i.Code == "VALUE_FALLBACK");
    }

    [Fact]
    public void Validation_of_the_procedure()
    {
        var bad = Procedure() with
        {
            Fields = [.. Procedure().Fields, new FormField { Key = "bad key" }, new FormField { Key = "given" }],
            AccountPatterns = [new() { Label = "x", Pattern = "NO_SEQ" }],
            Attributes =
            [
                new() { Name = "servicePrincipalName", Value = "\"x\"" },
                new() { Name = "userAccountControl", Value = "\"66048\"" },
                new() { Name = "mail", Value = "$later + nofield" },
                new() { Name = "later", Value = "\"x\"" },
                new() { Name = "title", Value = "attr(\"title\")" },
                new() { Name = "department", Value = "upper(" },
            ],
            Culture = "xx-NOPE",
        };
        var problems = UserCreationProcedure.Validate(bad);
        Assert.Contains(problems, p => p.Contains("bad key", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("repeated", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("NO_SEQ", StringComparison.Ordinal));
        Assert.Equal(2, problems.Count(p => p.Contains("never sets", StringComparison.Ordinal)));
        Assert.Contains(problems, p => p.Contains("$later is not defined above", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("unknown field 'nofield'", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("only for offboarding", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("Unknown culture", StringComparison.Ordinal));
        Assert.Empty(UserCreationProcedure.Validate(Procedure()));
        Assert.Empty(UserCreationProcedure.Validate(new UserCreationSettings()));

        var plan = UserCreationProcedure.Plan(bad, Request(), [], Domain().Context(TestDomain.Settings with { UserCreation = bad }));
        Assert.Contains(plan.Issues, i => i.Code == "PROCEDURE_INVALID");
        Assert.False(plan.CanExecute);
    }

    [Fact]
    public void Default_procedure_works_like_before()
    {
        var d = TestDomain.Standard();
        var r = new UserCreationRequest
        {
            Fields = new Dictionary<string, string> { ["given"] = "Ana", ["surname"] = "Lopez" },
            Ticket = "1",
        };
        var plan = UserCreationProcedure.Plan(new UserCreationSettings(), r, d.SamNames("U"), d.Context());
        Assert.True(plan.CanExecute, string.Join("\n", plan.Issues));
        Assert.Equal("U00051", plan.SamAccountName);
        Assert.Equal("ana.lopez@example.local", plan.Value("mail"));
        Assert.Equal("Ana Lopez (U00051)", plan.Cn); // "Ana Lopez" exists: CN fallback
    }
}

public class OffboardingProcedureTests
{
    internal static AppSettings Settings() => TestDomain.Settings with
    {
        Offboarding = new OffboardingSettings
        {
            DescriptionPattern = "",
            Culture = "en-US",
            Changes =
            [
                new() { Name = "title", Value = "join(\"-\", match(attr(\"title\"), \"^\\\\s*(\\\\d+)\\\\s*[-–—]{1,2}\", 1), \"DISABLED \" + date(\"MMM d, yyyy\", \"\", \"en-US\") + \" (\" + date(\"MMM d, yyyy\", \"+1M\", \"en-US\") + \")\")" },
                new() { Name = "extensionAttribute4", Value = "\"Archive \" + date(\"MMM d, yyyy\", \"+1M\", \"en-US\")" },
                new() { Name = "msExchHideFromAddressLists", Value = "\"TRUE\"" },
                new() { Name = "manager", Action = ChangeAction.Clear },
            ],
            GroupRemoval = GroupRemoval.All,
            UnprotectToMove = true,
        },
    };

    internal static (TestDomain Domain, DirectoryObject User) Domain()
    {
        var d = TestDomain.Standard();
        var user = d.AddUser(TestDomain.UsersOu, "U81020", "Omar", "Vela", groups: [TestDomain.Group("GG-Projects"), TestDomain.Group("GG-VPN"), TestDomain.Group("GG-Tier0")],
            extra: [("title", "4521 - Buyer"), ("manager", "CN=Ana Lopez," + TestDomain.UsersOu), ("extensionAttribute4", "old")]);
        return (d, user);
    }

    private static readonly OffboardingRequest Request = new() { Reason = "Long absence", Ticket = "INC-7", Operator = "EXAMPLE\\operator1", RemoveAllGroups = true };

    [Fact]
    public void Changes_of_the_procedure()
    {
        var (d, user) = Domain();
        var plan = OffboardingPlanner.Plan(user, d.GroupsOf(user), Request, d.Context(Settings()), protectedFromDeletion: true);
        Assert.True(plan.CanExecute, string.Join("\n", plan.Issues));
        string After(string name) => plan.Changes.Single(c => c.Name == name).After.FirstOrDefault() ?? "(cleared)";
        Assert.Equal("4521-DISABLED Nov 24, 2026 (Dec 24, 2026)", After("title"));
        Assert.Equal("Archive Dec 24, 2026", After("extensionAttribute4"));
        Assert.Equal("TRUE", After("msExchHideFromAddressLists"));
        Assert.Equal("(cleared)", After("manager"));
        Assert.Equal([TestDomain.Group("GG-Projects"), TestDomain.Group("GG-VPN")], plan.GroupsToRemove); // never the protected one
        Assert.True(plan.UnprotectFirst);
        Assert.True(plan.ProtectAfter);
        Assert.Equal("", plan.DescriptionAfter == plan.DescriptionBefore ? "" : "changed");
        Snapshot.Match("plan.offboarding-procedure.txt", PlanText.Render(plan, new Translator("en")));
    }

    [Fact]
    public void Title_without_number_and_protected_without_permission()
    {
        var (d, _) = Domain();
        var plain = d.AddUser(TestDomain.UsersOu, "U81021", "Ines", "Sol", extra: [("title", "Buyer")]);
        var plan = OffboardingPlanner.Plan(plain, [], Request, d.Context(Settings()));
        Assert.Equal("DISABLED Nov 24, 2026 (Dec 24, 2026)", plan.Changes.Single(c => c.Name == "title").After[0]);
        Assert.False(plan.UnprotectFirst);

        var settings = Settings() with { Offboarding = Settings().Offboarding with { UnprotectToMove = false } };
        Assert.Contains(OffboardingPlanner.Plan(plain, [], Request, d.Context(settings), protectedFromDeletion: true).Issues, i => i.Code == "PROTECTED_FROM_DELETION");
    }

    [Fact]
    public void Search_base_and_target_ou_of_the_procedure()
    {
        var (d, _) = Domain();
        var elsewhere = d.AddUser("OU=Field," + TestDomain.Root, "U81022", "Pia", "Mar");
        var settings = Settings() with { Offboarding = Settings().Offboarding with { SearchBase = TestDomain.Root, TargetOU = "OU=Archive," + TestDomain.UsersOu } };
        var plan = OffboardingPlanner.Plan(elsewhere, [], Request, d.Context(settings));
        Assert.True(plan.CanExecute, string.Join("\n", plan.Issues));
        Assert.Equal("CN=Pia Mar,OU=Archive," + TestDomain.UsersOu, plan.NewDn);

        var outside = Settings() with { Offboarding = Settings().Offboarding with { TargetOU = "OU=Gone," + TestDomain.Base } };
        Assert.Contains(OffboardingPlanner.Plan(elsewhere, [], Request, d.Context(outside)).Issues, i => i.Code == "OU_NOT_CONFIGURED");
    }

    [Fact]
    public void Validation()
    {
        var bad = new OffboardingSettings
        {
            Changes = [new() { Name = "userAccountControl", Value = "\"514\"" }, new() { Name = "nTSecurityDescriptor", Value = "\"x\"" }, new() { Name = "title", Value = "given" }, new() { Name = "info", Value = "$nope" }],
            TargetOU = "not a dn",
        };
        var problems = OffboardingPlanner.Validate(bad);
        Assert.Equal(2, problems.Count(p => p.Contains("never changes", StringComparison.Ordinal)));
        Assert.Contains(problems, p => p.Contains("unknown field 'given'", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("$nope", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("TargetOU", StringComparison.Ordinal));
        Assert.Empty(OffboardingPlanner.Validate(Settings().Offboarding));
        Assert.Contains("extensionAttribute4", OffboardingPlanner.AttributesToRead(Settings().Offboarding));
    }
}

public class DeletionProtectionTests
{
    /// <summary>Self-relative SD with owner, a DACL of one allow ACE (Authenticated Users) and one object ACE.</summary>
    internal static byte[] Descriptor()
    {
        byte[] authenticatedUsers = [1, 1, 0, 0, 0, 0, 0, 5, 11, 0, 0, 0];
        var allow = new List<byte> { 0x00, 0x00, 0, 0 };
        allow.AddRange(BitConverter.GetBytes(0x000F01FFu));
        allow.AddRange(authenticatedUsers);
        BitConverter.GetBytes((ushort)allow.Count).CopyTo(allow.ToArray(), 2);
        allow[2] = (byte)allow.Count;
        var objectAce = new List<byte> { 0x05, 0x00, 0, 0 };
        objectAce.AddRange(BitConverter.GetBytes(0x00000100u));
        objectAce.AddRange(BitConverter.GetBytes(1u)); // object type present
        objectAce.AddRange(Guid.Parse("00299570-246d-11d0-a768-00aa006e0529").ToByteArray());
        objectAce.AddRange(authenticatedUsers);
        objectAce[2] = (byte)objectAce.Count;
        var acl = new List<byte> { 4, 0, 0, 0, 2, 0, 0, 0 };
        acl.AddRange(allow);
        acl.AddRange(objectAce);
        acl[2] = (byte)acl.Count;
        byte[] owner = [1, 1, 0, 0, 0, 0, 0, 5, 18, 0, 0, 0];
        var sd = new List<byte> { 1, 0 };
        sd.AddRange(BitConverter.GetBytes((ushort)(0x8000 | 0x0004 | 0x0400)));
        sd.AddRange(BitConverter.GetBytes(20u));                          // owner
        sd.AddRange(BitConverter.GetBytes(0u));                           // group
        sd.AddRange(BitConverter.GetBytes(0u));                           // sacl
        sd.AddRange(BitConverter.GetBytes((uint)(20 + owner.Length)));    // dacl
        sd.AddRange(owner);
        sd.AddRange(acl);
        return [.. sd];
    }

    [Fact]
    public void Protect_and_unprotect_touch_only_that_ace()
    {
        var original = Descriptor();
        Assert.False(DeletionProtection.IsProtected(original));
        var protectedSd = DeletionProtection.Apply(original, protect: true)!;
        Assert.True(DeletionProtection.IsProtected(protectedSd));
        Assert.Equal(3, BitConverter.ToUInt16(protectedSd, 24));         // one more ACE
        Assert.Equal(0x01, protectedSd[28]);                              // the deny ACE is first
        Assert.Equal(0u, BitConverter.ToUInt32(protectedSd, 4));          // owner not sent (DACL only)
        Assert.Null(DeletionProtection.Apply(protectedSd, protect: true)); // already protected

        var unprotected = DeletionProtection.Apply(protectedSd, protect: false)!;
        Assert.False(DeletionProtection.IsProtected(unprotected));
        Assert.Equal(2, BitConverter.ToUInt16(unprotected, 24));
        // The other two ACEs are byte-for-byte the same as in the original DACL.
        var originalAces = original[(32 + 8)..];
        Assert.Equal(originalAces, unprotected[28..]);
        Assert.Null(DeletionProtection.Apply(unprotected, protect: false));
        Assert.Equal(0x0400, BitConverter.ToUInt16(unprotected, 2) & 0x0400); // auto-inherited flag kept
    }

    [Fact]
    public void A_deny_ace_with_more_rights_only_loses_the_protection_bits()
    {
        var sd = DeletionProtection.Apply(Descriptor(), protect: true)!;
        BitConverter.GetBytes(DeletionProtection.Mask | 0x20u).CopyTo(sd, 28 + 4); // deny also "write property"
        var after = DeletionProtection.Apply(sd, protect: false)!;
        Assert.Equal(3, BitConverter.ToUInt16(after, 24));
        Assert.Equal(0x20u, BitConverter.ToUInt32(after, 28 + 4));
        Assert.Throws<FormatException>(() => DeletionProtection.IsProtected([1, 2, 3]));
    }
}

public class ProcedureOperationTests
{
    private static string Folder() => Path.Combine(Path.GetTempPath(), "deckside-test-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Create_executes_every_step_and_never_writes_the_password()
    {
        var d = UserCreationProcedureTests.Domain();
        var directory = new RecordingDirectory(d);
        var guarded = new GuardedDirectory(directory, TestDomain.Root);
        var settings = TestDomain.Settings with { UserCreation = UserCreationProcedureTests.Procedure() };
        var t = new Translator("en");
        var plan = UserCreationOperation.Plan(guarded, settings, TestDomain.Profiles(), UserCreationProcedureTests.Request() with { Profiles = ["Accounting"] }, TestDomain.Clock, t);
        Assert.True(plan.CanExecute, string.Join("\n", plan.Issues));
        Assert.Equal("U81051", plan.SamAccountName);
        var root = Folder();
        try
        {
            var result = UserCreationOperation.Execute(guarded, settings, plan, "S3cret-Initial!9", TestDomain.Clock, t, root);
            Assert.Equal("CREATED", result.Status);
            var created = directory.Get(plan.Dn, ["mail"])!;
            Assert.Equal("Joseluis.Perezgarcia@example.com", created.Get("mail"));
            Assert.Equal("512", created.Get("userAccountControl"));
            Assert.Equal(
                ["ADD " + plan.Dn, "PASSWORD " + plan.Dn, "MODIFY " + plan.Dn + " pwdLastSet", "MODIFY " + plan.Dn + " userAccountControl", "PROTECT " + plan.Dn,
                 "ADDMEMBER " + TestDomain.Group("GG-Accounting") + " " + plan.Dn, "ADDMEMBER " + TestDomain.Group("GG-VPN") + " " + plan.Dn],
                directory.Writes);
            foreach (var file in System.IO.Directory.EnumerateFiles(result.EvidenceFolder))
            {
                Assert.DoesNotContain("S3cret-Initial!9", File.ReadAllText(file), StringComparison.Ordinal);
            }

            Assert.True(File.Exists(Path.Combine(result.EvidenceFolder, "plan.txt")));
        }
        finally
        {
            if (System.IO.Directory.Exists(root))
            {
                System.IO.Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void Create_stops_if_a_value_was_taken_after_the_preview()
    {
        var d = UserCreationProcedureTests.Domain();
        var directory = new RecordingDirectory(d);
        var settings = TestDomain.Settings with { UserCreation = UserCreationProcedureTests.Procedure() };
        var t = new Translator("en");
        var plan = UserCreationOperation.Plan(directory, settings, TestDomain.Profiles(), UserCreationProcedureTests.Request(), TestDomain.Clock, t);
        d.AddUser(TestDomain.UsersOu, plan.SamAccountName, "Someone", "Faster"); // another admin took the number
        var root = Folder();
        try
        {
            var result = UserCreationOperation.Execute(directory, settings, plan, "S3cret-Initial!9", TestDomain.Clock, t, root);
            Assert.Equal("FAILED", result.Status);
            Assert.Empty(directory.Writes);
        }
        finally
        {
            System.IO.Directory.Delete(root, true);
        }
    }

    [Fact]
    public void Offboarding_backs_up_then_changes_in_order()
    {
        var (d, user) = OffboardingProcedureTests.Domain();
        var directory = new RecordingDirectory(d);
        directory.Protected.Add(user.Dn);
        var guarded = new GuardedDirectory(directory, TestDomain.Root);
        var settings = OffboardingProcedureTests.Settings();
        var t = new Translator("en");
        var found = OffboardingOperation.Find(guarded, settings, "u81020");
        Assert.NotNull(found);
        var plan = OffboardingOperation.Plan(guarded, settings, TestDomain.Profiles(), found!, new OffboardingRequest { Reason = "Leave", Ticket = "INC-7", Operator = "op", RemoveAllGroups = true }, TestDomain.Clock, t);
        Assert.True(plan.CanExecute, string.Join("\n", plan.Issues));
        var root = Folder();
        try
        {
            var result = OffboardingOperation.Execute(guarded, settings, plan, TestDomain.Clock, t, root);
            Assert.Equal("OFFBOARDED", result.Status);
            var writes = directory.Writes;
            Assert.Equal("UNPROTECT " + user.Dn, writes[0]);
            Assert.Equal("MODIFY " + user.Dn + " title", writes[1]);
            Assert.Contains("MODIFY " + user.Dn + " manager", writes);
            Assert.Contains("REMOVEMEMBER " + TestDomain.Group("GG-VPN") + " " + user.Dn, writes);
            Assert.DoesNotContain(writes, w => w.Contains("GG-Tier0", StringComparison.Ordinal));
            Assert.Equal("MOVE " + user.Dn + " -> " + TestDomain.DisabledOu, writes[^2]);
            Assert.Equal("PROTECT CN=Omar Vela," + TestDomain.DisabledOu, writes[^1]);
            var before = File.ReadAllText(Path.Combine(result.EvidenceFolder, "before.json"));
            Assert.Contains("GG-VPN", before, StringComparison.Ordinal);
            Assert.Contains("4521 - Buyer", before, StringComparison.Ordinal);
        }
        finally
        {
            if (System.IO.Directory.Exists(root))
            {
                System.IO.Directory.Delete(root, true);
            }
        }
    }

    [Fact]
    public void Protection_goes_through_the_gate()
    {
        var directory = new RecordingDirectory(TestDomain.Standard());
        var guarded = new GuardedDirectory(directory, TestDomain.Root);
        Assert.Equal("OUTSIDE_MASTER_OU", Assert.Throws<DirectoryException>(() => guarded.SetProtectedFromDeletion("CN=x,OU=Other," + TestDomain.Base, false)).Code);
        Assert.Empty(directory.Writes);
    }
}

public class ProcedureSettingsTests
{
    [Fact]
    public void Procedures_round_trip_through_settings_json()
    {
        var settings = TestDomain.Settings with { UserCreation = UserCreationProcedureTests.Procedure(), Offboarding = OffboardingProcedureTests.Settings().Offboarding };
        var json = SettingsWriter.ToJson(settings);
        var r = SettingsLoader.Parse(json);
        Assert.Empty(r.Warnings);
        Assert.Equal(json, SettingsWriter.ToJson(r.Settings));
        Assert.Equal("U89{seq:3}", r.Settings.UserCreation.AccountPatterns[1].Pattern);
        Assert.Equal(ChangeAction.Clear, r.Settings.Offboarding.Changes[3].Action);
        Assert.Equal(GroupRemoval.All, r.Settings.Offboarding.GroupRemoval);
        Assert.Contains("\"Action\": \"Clear\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void A_procedure_with_problems_is_kept_and_reported()
    {
        var json = """
        { "MasterOU": "OU=Deckside Test,DC=example,DC=local",
          "UserCreation": { "Fields": [ { "Key": "given" } ], "Attributes": [ { "Name": "servicePrincipalName", "Value": "given" } ] },
          "Offboarding": { "Changes": "nope" } }
        """;
        var r = SettingsLoader.Parse(json);
        Assert.Contains(r.Warnings, w => w.Key == "UserCreation" && w.Code == "PROCEDURE_INVALID");
        Assert.Contains(r.Warnings, w => w.Key == "Offboarding" && w.Code == "INVALID_VALUE");
        Assert.Equal("servicePrincipalName", r.Settings.UserCreation.Attributes[0].Name); // kept so it can be fixed
        Assert.Empty(r.Settings.Offboarding.Changes);                                   // unreadable: default
    }
}

public class OffboardingScopeProblemsTests
{
    private static IReadOnlyList<string> Problems(AppSettings s) => OffboardingPlanner.ScopeProblems(s, new Translator("en"));

    [Fact]
    public void Each_missing_piece_is_named_with_its_ou()
    {
        Assert.Empty(Problems(TestDomain.Settings));
        Assert.Equal(["The master OU is not configured."], Problems(TestDomain.Settings with { MasterOU = "" }));

        var noDestination = Problems(TestDomain.Settings with { DisabledOU = "" });
        Assert.Contains("There is no destination", Assert.Single(noDestination), StringComparison.Ordinal);

        // A disabled OU outside the master OU (e.g. built in code, not cleared by the loader).
        var outside = Problems(TestDomain.Settings with { DisabledOU = "OU=Gone," + TestDomain.Base });
        Assert.Contains("OU=Gone", Assert.Single(outside), StringComparison.Ordinal);

        // TargetOU of the procedure replaces the disabled OU.
        Assert.Empty(Problems(TestDomain.Settings with { DisabledOU = "", Offboarding = new OffboardingSettings { TargetOU = "OU=Archive," + TestDomain.UsersOu } }));
        Assert.Contains("target OU", Assert.Single(Problems(TestDomain.Settings with { Offboarding = new OffboardingSettings { TargetOU = "OU=X," + TestDomain.Base } })), StringComparison.Ordinal);
        Assert.Contains("search base", Assert.Single(Problems(TestDomain.Settings with { Offboarding = new OffboardingSettings { SearchBase = "OU=X," + TestDomain.Base } })), StringComparison.Ordinal);

        // The plan shows the same specific message.
        var d = TestDomain.Standard();
        var plan = OffboardingPlanner.Plan(d.Get("U00001"), [], new OffboardingRequest { Reason = "r", Ticket = "1", Operator = "op" }, d.Context(TestDomain.Settings with { DisabledOU = "" }));
        Assert.Contains(plan.Issues, i => i.Code == "OU_NOT_CONFIGURED" && i.Message.Contains("There is no destination", StringComparison.Ordinal));
    }
}
