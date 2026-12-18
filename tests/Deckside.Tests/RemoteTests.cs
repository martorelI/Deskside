using System.Text.Json;
using Deckside.Core.Localization;
using Deckside.Core.Remote;
using Deckside.Core.Settings;
using Deckside.Directory;
using Deckside.Operations;
using Deckside.Tests.Support;

namespace Deckside.Tests;

public class RemoteScriptsTests
{
    [Fact]
    public void Catalog_is_consistent()
    {
        Assert.Equal(RemoteCommands.All.Count, RemoteCommands.All.Select(c => c.Code).Distinct().Count());
        Assert.Equal(RemoteCommandKind.Disruptive, RemoteCommands.Find("restart")!.Kind);
        Assert.True(RemoteCommands.Find("RESTART")!.UsesDelay && RemoteCommands.Find("RESTART")!.UsesMessage);
        Assert.All(RemoteCommands.All.Where(c => c.Kind == RemoteCommandKind.Read), c => Assert.DoesNotContain("shutdown", c.Script, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Parameters_are_filled_in_safely()
    {
        var restart = RemoteCommands.Find("RESTART")!;
        var script = RemoteScripts.Render(restart, 999999, "Save your work'; Remove-Item C:\\ -Recurse; '\r\nbye");
        Assert.Contains("/t 86400", script, StringComparison.Ordinal);                       // clamped
        Assert.DoesNotContain("/d ", script, StringComparison.Ordinal);                      // same as the command that shows the centered warning
        Assert.Contains("/c 'Save your work''; Remove-Item C:\\ -Recurse; ''bye'", script, StringComparison.Ordinal); // quote doubled, newline removed
        Assert.Equal(RemoteScripts.MaxMessageLength, RemoteScripts.SafeMessage(new string('x', 500)).Length);
        Assert.Contains("/t 0 ", RemoteScripts.Render(restart, -5, "m"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("pc01.example.local", true)]
    [InlineData("PC-01", true)]
    [InlineData("pc01; Restart-Computer", false)]
    [InlineData("pc01 example", false)]
    [InlineData("$(evil)", false)]
    [InlineData("", false)]
    public void Computer_names(string name, bool ok) => Assert.Equal(ok, RemoteScripts.IsValidComputer(name));

    [Fact]
    public void Payload_carries_the_credential_only_when_typed()
    {
        var withUser = JsonDocument.Parse(RemoteScripts.Payload(["pc01.example.local"], "x", 500, 5, false, 0, "EXAMPLE\\op", "pw")).RootElement;
        Assert.Equal(256, withUser.GetProperty("Throttle").GetInt32());
        Assert.Equal(10, withUser.GetProperty("Timeout").GetInt32());
        Assert.Equal("pw", withUser.GetProperty("Password").GetString());
        var session = JsonDocument.Parse(RemoteScripts.Payload(["pc01"], "x", 8, 60, true, 5986, null, "ignored")).RootElement;
        Assert.Equal(JsonValueKind.Null, session.GetProperty("Password").ValueKind);
        Assert.Throws<ArgumentException>(() => RemoteScripts.Payload(["bad name"], "x", 8, 60, false, 0, null, null));
        Assert.Throws<ArgumentException>(() => RemoteScripts.Payload([], "x", 8, 60, false, 0, null, null));
        // The bootstrap never contains data: it only reads standard input.
        Assert.DoesNotContain("pc01", RemoteScripts.Bootstrap, StringComparison.Ordinal);
    }

    [Fact]
    public void Output_is_read_per_computer()
    {
        var json = """
            [{"Computer":"pc01","State":"Completed","Values":{"Pending":"True","LastBoot":"2026-12-01 08:00"},"Error":""},
             {"Computer":"pc02","State":"Failed","Values":{},"Error":"WinRM cannot complete the operation"},
             {"Computer":"pc03","State":"Running","Values":{},"Error":""}]
            """;
        var r = RemoteScripts.Parse("WARNING: noise\r\n" + json, ["pc01", "pc02", "pc03", "pc04"]);
        Assert.Equal([RemoteResult.Ok, RemoteResult.Failed, RemoteResult.Timeout, RemoteResult.NotRun], r.Select(x => x.Status));
        Assert.Equal("True", r[0].Value("pending"));
        Assert.Equal(["Pending", "LastBoot"], r[0].Values.Select(v => v.Key));
        Assert.Contains("WinRM", r[1].Error, StringComparison.Ordinal);
        Assert.All(RemoteScripts.Parse("", ["a", "b"]), x => Assert.Equal(RemoteResult.NotRun, x.Status));
        Assert.Equal(RemoteResult.Ok, Assert.Single(RemoteScripts.Parse("""{"Computer":"pc09","State":"Completed","Values":{},"Error":""}""", ["pc09"])).Status);
    }

    [Fact]
    public void Remote_settings_round_trip_and_ranges()
    {
        var s = SettingsLoader.Parse("""{ "Remote": { "ThrottleLimit": 900, "TimeoutSeconds": 60, "UseSsl": true, "RestartDelaySeconds": 600, "RestartMessage": "Bye" } }""");
        Assert.Contains(s.Warnings, w => w.Key == "Remote.ThrottleLimit" && w.Code == "OUT_OF_RANGE");
        Assert.Equal(32, s.Settings.Remote.ThrottleLimit);
        Assert.Equal(60, s.Settings.Remote.TimeoutSeconds);
        Assert.True(s.Settings.Remote.UseSsl);
        Assert.Equal("Bye", s.Settings.Remote.RestartMessage);
        Assert.Contains("\"RestartDelaySeconds\": 600", SettingsWriter.ToJson(s.Settings), StringComparison.Ordinal);
    }
}

public class RemoteOperationTests
{
    /// <summary>Records the payload and answers like the bootstrap would.</summary>
    private sealed class FakeRunner(Func<IReadOnlyList<string>, string> answer) : IRemoteRunner
    {
        public string Payload { get; private set; } = "";

        public string Run(string payload, CancellationToken cancellation)
        {
            Payload = payload;
            var computers = JsonDocument.Parse(payload).RootElement.GetProperty("Computers").EnumerateArray().Select(e => e.GetString()!).ToList();
            return answer(computers);
        }
    }

    private static string Answer(IReadOnlyList<string> computers) =>
        "[" + string.Join(",", computers.Select((c, i) => i == 0
            ? "{\"Computer\":\"" + c + "\",\"State\":\"Completed\",\"Values\":{\"Pending\":\"True\"},\"Error\":\"\"}"
            : "{\"Computer\":\"" + c + "\",\"State\":\"Failed\",\"Values\":{},\"Error\":\"Access denied for EXAMPLE\\\\op with S3cret-Pass!\"}")) + "]";

    [Fact]
    public void Lists_the_computers_of_an_ou_inside_the_master_ou()
    {
        var directory = new RecordingDirectory(TestDomain.Standard());
        var list = RemoteCommandOperation.Computers(directory, TestDomain.Settings, TestDomain.ComputersOu, subOus: true, CancellationToken.None);
        Assert.Equal(["PC00003", "PC00009"], list.Select(t => t.Name));
        Assert.Equal("pc00003.example.local", list[0].Host);
        Assert.Equal("OUTSIDE_MASTER_OU", Assert.Throws<DirectoryException>(() =>
            RemoteCommandOperation.Computers(directory, TestDomain.Settings, "OU=Servers," + TestDomain.Base, true, CancellationToken.None)).Code);
        Assert.Equal("MASTER_OU_NOT_CONFIGURED", Assert.Throws<DirectoryException>(() =>
            RemoteCommandOperation.Computers(directory, TestDomain.Settings with { MasterOU = "" }, TestDomain.ComputersOu, true, CancellationToken.None)).Code);
    }

    [Fact]
    public void Runs_records_and_never_writes_the_password()
    {
        var directory = new RecordingDirectory(TestDomain.Standard());
        var targets = RemoteCommandOperation.Computers(directory, TestDomain.Settings, TestDomain.ComputersOu, true, CancellationToken.None);
        var runner = new FakeRunner(Answer);
        var root = Path.Combine(Path.GetTempPath(), "deckside-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (results, folder) = RemoteCommandOperation.Run(runner, TestDomain.Settings, TestDomain.ComputersOu, targets, RemoteCommands.Find("PENDING_REBOOT")!,
                300, "", "EXAMPLE\\op", "EXAMPLE\\op", "S3cret-Pass!", TestDomain.Clock, new Translator("en"), root, CancellationToken.None);
            Assert.Equal([RemoteResult.Ok, RemoteResult.Failed], results.Select(r => r.Status));
            Assert.Contains("S3cret-Pass!", runner.Payload, StringComparison.Ordinal); // only on standard input
            Assert.Equal(["computers.txt", "log.txt", "results.csv", "script.ps1"], System.IO.Directory.GetFiles(folder).Select(Path.GetFileName).Order());
            foreach (var file in System.IO.Directory.GetFiles(folder))
            {
                Assert.DoesNotContain("S3cret-Pass!", File.ReadAllText(file), StringComparison.Ordinal);
            }

            Assert.StartsWith("REMOTE_", Path.GetFileName(folder), StringComparison.Ordinal);
            Assert.Contains("Pending", File.ReadAllText(Path.Combine(folder, "results.csv")), StringComparison.Ordinal);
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
    public void Refuses_computers_outside_the_chosen_ou_or_with_bad_names()
    {
        var runner = new FakeRunner(Answer);
        var t = new Translator("en");
        var stray = new RemoteTarget("PC00020", "pc00020.example.local", "CN=PC00020,OU=Servers," + TestDomain.Base, "", null, true);
        Assert.Equal("OUTSIDE_SCOPE", Assert.Throws<DirectoryException>(() => RemoteCommandOperation.Run(runner, TestDomain.Settings, TestDomain.ComputersOu, [stray],
            RemoteCommands.All[0], 0, "", "op", null, null, TestDomain.Clock, t, Path.GetTempPath(), CancellationToken.None)).Code);
        var bad = new RemoteTarget("X", "x;y", "CN=X," + TestDomain.ComputersOu, "", null, true);
        Assert.Equal("INVALID_COMPUTER_NAME", Assert.Throws<DirectoryException>(() => RemoteCommandOperation.Run(runner, TestDomain.Settings, TestDomain.ComputersOu, [bad],
            RemoteCommands.All[0], 0, "", "op", null, null, TestDomain.Clock, t, Path.GetTempPath(), CancellationToken.None)).Code);
        Assert.Equal("", runner.Payload); // nothing was sent
    }
}

public class CustomRemoteCommandTests
{
    private static readonly CustomRemoteCommand Chrome = new()
    {
        Name = "Chrome version",
        Description = "Installed version.",
        Kind = RemoteCommandKind.Read,
        Script = "[pscustomobject]@{ Chrome = '1.0' }",
    };

    [Fact]
    public void Validation()
    {
        Assert.Empty(CustomRemoteCommand.Validate([Chrome]));
        var problems = CustomRemoteCommand.Validate(
        [
            Chrome,
            Chrome with { Description = "again" },
            new() { Name = "Pending restart", Script = "x" }, // the English title of a built-in command
            new() { Name = "Empty", Script = "  " },
            new() { Name = " ", Script = "x" },
            new() { Name = "Huge", Script = new string('x', CustomRemoteCommand.MaxScriptLength + 1) },
        ]);
        Assert.Equal(2, problems.Count(p => p.Contains("repeated", StringComparison.Ordinal)));
        Assert.Contains(problems, p => p.Contains("empty", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("no name", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("20000", StringComparison.Ordinal));
    }

    [Fact]
    public void Settings_round_trip_and_free_command_switch()
    {
        var settings = TestDomain.Settings with { Remote = new RemoteSettings { CustomCommands = [Chrome], AllowFreeCommand = false } };
        var json = SettingsWriter.ToJson(settings);
        var r = SettingsLoader.Parse(json);
        Assert.Empty(r.Warnings);
        Assert.Equal("Chrome version", Assert.Single(r.Settings.Remote.CustomCommands).Name);
        Assert.Equal(RemoteCommandKind.Read, r.Settings.Remote.CustomCommands[0].Kind);
        Assert.False(r.Settings.Remote.AllowFreeCommand);
        Assert.Equal(json, SettingsWriter.ToJson(r.Settings));
        Assert.True(new RemoteSettings().AllowFreeCommand);

        var bad = SettingsLoader.Parse("""{ "Remote": { "CustomCommands": [ { "Name": "", "Script": "x" } ] } }""");
        Assert.Contains(bad.Warnings, w => w.Key == "Remote.CustomCommands" && w.Code == "PROCEDURE_INVALID");
    }

    [Fact]
    public void Custom_and_free_commands()
    {
        var custom = Chrome.ToCommand();
        Assert.Equal("CUSTOM:Chrome version", custom.Code);
        Assert.Equal(RemoteCommandKind.Read, custom.Kind);
        var free = RemoteCommands.Free("Get-Process");
        Assert.Equal(RemoteCommandKind.Disruptive, free.Kind); // never less than the strongest confirmation
        Assert.Equal(RemoteCommands.FreeCode, free.Code);
        Assert.Contains("$lines", RemoteScripts.Bootstrap, StringComparison.Ordinal); // text output becomes the Output column
    }

    [Fact]
    public void Syntax_errors_from_the_checker()
    {
        Assert.Empty(PowerShellSyntax.ParseErrors(""));
        Assert.Empty(PowerShellSyntax.ParseErrors("[]"));
        Assert.Equal(["Line 1: Missing closing ')'"], PowerShellSyntax.ParseErrors("\"Line 1: Missing closing ')'\""));
        Assert.Equal(2, PowerShellSyntax.ParseErrors("[\"Line 1: a\",\"Line 2: b\"]").Count);
        Assert.DoesNotContain("Invoke-Expression", PowerShellSyntax.Checker, StringComparison.OrdinalIgnoreCase); // it only parses
    }

    [Fact]
    public void Free_command_is_recorded_as_not_validated()
    {
        var directory = new RecordingDirectory(TestDomain.Standard());
        var targets = RemoteCommandOperation.Computers(directory, TestDomain.Settings, TestDomain.ComputersOu, true, CancellationToken.None);
        var root = Path.Combine(Path.GetTempPath(), "deckside-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var runner = new EchoRunner();
            var (results, folder) = RemoteCommandOperation.Run(runner, TestDomain.Settings, TestDomain.ComputersOu, targets, RemoteCommands.Free("Get-Date"),
                0, "", "op", null, null, TestDomain.Clock, new Translator("en"), root, CancellationToken.None);
            Assert.All(results, r => Assert.Equal("text", r.Value("Output")));
            Assert.Contains("could not validate", File.ReadAllText(Path.Combine(folder, "log.txt")), StringComparison.Ordinal);
            Assert.Equal("Get-Date", File.ReadAllText(Path.Combine(folder, "script.ps1")).Trim());
        }
        finally
        {
            if (System.IO.Directory.Exists(root))
            {
                System.IO.Directory.Delete(root, true);
            }
        }
    }

    private sealed class EchoRunner : IRemoteRunner
    {
        public string Run(string payload, CancellationToken cancellation)
        {
            var computers = JsonDocument.Parse(payload).RootElement.GetProperty("Computers").EnumerateArray().Select(e => e.GetString()!);
            return "[" + string.Join(",", computers.Select(c => "{\"Computer\":\"" + c + "\",\"State\":\"Completed\",\"Values\":{\"Output\":\"text\"},\"Error\":\"\"}")) + "]";
        }
    }
}

public class TargetSelectionTests
{
    [Fact]
    public void None_then_single_clicks_select_again()
    {
        var s = new TargetSelection();
        string[] shown = ["pc01", "pc02", "pc03"];
        s.SetShown(shown, _ => true);   // All
        Assert.Equal(3, s.Count);
        s.SetShown(shown, _ => false);  // None
        Assert.Equal(0, s.Count);
        Assert.True(s.Toggle("pc02"));  // a single click after None ticks it
        Assert.True(s.Contains("PC02"));
        Assert.False(s.Toggle("pc02")); // and a second click unticks it
        Assert.True(s.Toggle("pc03"));
        Assert.Equal(1, s.Count);
    }

    [Fact]
    public void All_with_a_filter_keeps_the_hidden_ones()
    {
        var s = new TargetSelection();
        s.Toggle("pc09");
        s.SetShown(["pc01", "pc02"], _ => true); // "All" while the filter hides pc09
        Assert.Equal(3, s.Count);
        s.SetShown(["pc01", "pc02"], h => h == "pc01"); // "Only enabled" on what is shown
        Assert.True(s.Contains("pc09"));
        Assert.False(s.Contains("pc02"));
        s.Clear();
        Assert.Equal(0, s.Count);
    }
}
