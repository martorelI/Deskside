using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Deckside.Core.Remote;

/// <summary>How much a remote command can affect the computers (decides the confirmation).</summary>
public enum RemoteCommandKind
{
    /// <summary>Only reads: runs without confirmation.</summary>
    Read,

    /// <summary>Changes something but does not interrupt the user: a simple confirmation.</summary>
    Change,

    /// <summary>Interrupts users (restart): the strong confirmation with the list of computers.</summary>
    Disruptive,
}

/// <summary>
/// A predefined command run with WinRM (PowerShell remoting). <see cref="Script"/> is the PowerShell that runs
/// on each computer; it returns one object whose properties become the columns of the result. It can use the
/// parameters <c>{delay}</c> (seconds) and <c>{message}</c>, filled in safely by <see cref="RemoteScripts.Render"/>.
/// </summary>
public sealed record RemoteCommand(string Code, string Title, string Description, RemoteCommandKind Kind, string Script)
{
    public bool UsesDelay => Script.Contains("{delay}", StringComparison.Ordinal);

    public bool UsesMessage => Script.Contains("{message}", StringComparison.Ordinal);
}

/// <summary>The built-in commands. Texts are English; the window translates titles and descriptions.</summary>
public static class RemoteCommands
{
    public static readonly IReadOnlyList<RemoteCommand> All =
    [
        new("TEST", "Test connection (WinRM)", "Checks that the computer answers by WinRM and shows its name and PowerShell version.", RemoteCommandKind.Read, """
            [pscustomobject][ordered]@{ Hostname = $env:COMPUTERNAME; PowerShell = $PSVersionTable.PSVersion.ToString() }
            """),

        new("LAST_BOOT", "Last restart and uptime", "When the computer was last started and how many days it has been on.", RemoteCommandKind.Read, """
            $os = Get-CimInstance Win32_OperatingSystem
            [pscustomobject][ordered]@{
                LastBoot = $os.LastBootUpTime.ToString('yyyy-MM-dd HH:mm')
                UptimeDays = [math]::Round(((Get-Date) - $os.LastBootUpTime).TotalDays, 1)
            }
            """),

        new("PENDING_REBOOT", "Pending restart", "Whether the computer is waiting for a restart (servicing, Windows Update, file renames, computer rename, ConfigMgr) and its last restart.", RemoteCommandKind.Read, """
            $r = [ordered]@{}
            $r.ComponentServicing = Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending'
            $r.WindowsUpdate = Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired'
            $pfro = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations -ErrorAction SilentlyContinue).PendingFileRenameOperations
            $r.FileRename = [bool]$pfro
            $active = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ActiveComputerName').ComputerName
            $next = (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Control\ComputerName\ComputerName').ComputerName
            $r.RenamePending = $active -ne $next
            $r.ConfigMgr = $false
            try {
                $s = Invoke-CimMethod -Namespace 'root\ccm\ClientSDK' -ClassName CCM_ClientUtilities -MethodName DetermineIfRebootPending -ErrorAction Stop
                $r.ConfigMgr = [bool]($s.RebootPending -or $s.IsHardRebootPending)
            } catch { }
            $r.Pending = [bool]($r.ComponentServicing -or $r.WindowsUpdate -or $r.FileRename -or $r.RenamePending -or $r.ConfigMgr)
            $os = Get-CimInstance Win32_OperatingSystem
            $r.LastBoot = $os.LastBootUpTime.ToString('yyyy-MM-dd HH:mm')
            [pscustomobject]$r
            """),

        new("OS_INFO", "Operating system", "Edition, version, build (with the update revision), architecture and install date.", RemoteCommandKind.Read, """
            $os = Get-CimInstance Win32_OperatingSystem
            $cv = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction SilentlyContinue
            [pscustomobject][ordered]@{
                OS = $os.Caption
                Release = $cv.DisplayVersion
                Build = '{0}.{1}' -f $os.BuildNumber, $cv.UBR
                Architecture = $os.OSArchitecture
                Installed = $os.InstallDate.ToString('yyyy-MM-dd')
            }
            """),

        new("LOGGED_ON", "Logged-on user", "The user signed in at the console, if any.", RemoteCommandKind.Read, """
            $u = (Get-CimInstance Win32_ComputerSystem).UserName
            [pscustomobject][ordered]@{ User = $(if ($u) { $u } else { '-' }) }
            """),

        new("DISK_SPACE", "Free disk space", "Free space of every fixed disk, in GB and percent.", RemoteCommandKind.Read, """
            $r = [ordered]@{}
            Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=3' | ForEach-Object {
                $r["$($_.DeviceID) free GB"] = [math]::Round($_.FreeSpace / 1GB, 1)
                $r["$($_.DeviceID) free %"] = $(if ($_.Size) { [math]::Round(100 * $_.FreeSpace / $_.Size) } else { 0 })
            }
            [pscustomobject]$r
            """),

        new("UPDATES", "Last installed updates", "The most recent update (hotfix), when it was installed and how many were installed in the last 30 days.", RemoteCommandKind.Read, """
            $h = @(Get-HotFix | Where-Object { $_.InstalledOn } | Sort-Object InstalledOn -Descending)
            [pscustomobject][ordered]@{
                LastUpdate = $(if ($h.Count) { $h[0].HotFixID } else { '-' })
                InstalledOn = $(if ($h.Count) { $h[0].InstalledOn.ToString('yyyy-MM-dd') } else { '-' })
                Last30Days = @($h | Where-Object { $_.InstalledOn -gt (Get-Date).AddDays(-30) }).Count
            }
            """),

        new("LOCAL_ADMINS", "Local administrators", "Members of the local Administrators group (found by its well-known SID, so it works in any language).", RemoteCommandKind.Read, """
            $name = ([System.Security.Principal.SecurityIdentifier]'S-1-5-32-544').Translate([System.Security.Principal.NTAccount]).Value.Split('\')[-1]
            $group = [ADSI]"WinNT://$env:COMPUTERNAME/$name,group"
            $members = @($group.psbase.Invoke('Members') | ForEach-Object { $_.GetType().InvokeMember('AdsPath', 'GetProperty', $null, $_, $null) -replace '^WinNT://', '' })
            [pscustomobject][ordered]@{ Count = $members.Count; Members = ($members -join '; ') }
            """),

        new("SECURE_CHANNEL", "Domain trust (secure channel)", "Whether the computer still trusts the domain (Test-ComputerSecureChannel).", RemoteCommandKind.Read, """
            [pscustomobject][ordered]@{ SecureChannel = [bool](Test-ComputerSecureChannel) }
            """),

        new("STOPPED_SERVICES", "Automatic services not running", "Services set to start automatically that are stopped.", RemoteCommandKind.Read, """
            $s = @(Get-CimInstance Win32_Service -Filter "StartMode='Auto' AND State<>'Running'" | Select-Object -ExpandProperty Name)
            [pscustomobject][ordered]@{ Count = $s.Count; Services = ($s -join '; ') }
            """),

        new("GPUPDATE", "Apply group policy", "Runs gpupdate /target:computer /force (computer policy only; users are not signed out).", RemoteCommandKind.Change, """
            $o = gpupdate.exe /target:computer /force 2>&1 | ForEach-Object { "$_".Trim() } | Where-Object { $_ }
            [pscustomobject][ordered]@{ ExitCode = $LASTEXITCODE; Result = (($o | Select-Object -Last 2) -join ' ') }
            """),

        new("CANCEL_RESTART", "Cancel a scheduled restart", "Cancels a restart scheduled with shutdown (for example by \"Restart\"). Exit code 1116 means there was none.", RemoteCommandKind.Change, """
            shutdown.exe /a 2>&1 | Out-Null
            [pscustomobject][ordered]@{ Cancelled = ($LASTEXITCODE -eq 0); ExitCode = $LASTEXITCODE }
            """),

        new("RESTART", "Restart (with warning)", "Schedules a restart with shutdown /r after the delay, showing the message to the signed-in user. It can be cancelled with \"Cancel a scheduled restart\".", RemoteCommandKind.Disruptive, """
            shutdown.exe /r /t {delay} /d p:0:0 /c '{message}' 2>&1 | Out-Null
            [pscustomobject][ordered]@{ Scheduled = ($LASTEXITCODE -eq 0); At = (Get-Date).AddSeconds({delay}).ToString('yyyy-MM-dd HH:mm'); ExitCode = $LASTEXITCODE }
            """),
    ];

    public static RemoteCommand? Find(string code) => All.FirstOrDefault(c => string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase));

    /// <summary>Code of the free command typed at the moment (always treated as disruptive).</summary>
    public const string FreeCode = "FREE";

    /// <summary>The command typed by the operator. Deckside cannot know what it does, so it always gets the strongest confirmation.</summary>
    public static RemoteCommand Free(string script) =>
        new(FreeCode, "Free command", "A PowerShell command typed now. Deckside only checks that it is well written; it cannot know what it does.", RemoteCommandKind.Disruptive, script);
}

/// <summary>A command defined in the settings (section Remote, CustomCommands), reviewed once and reused.</summary>
public sealed record CustomRemoteCommand
{
    public string Name { get; init; } = "";

    public string Description { get; init; } = "";

    /// <summary>Decides the confirmation, as for the built-in commands. Declared by whoever writes the command.</summary>
    public RemoteCommandKind Kind { get; init; } = RemoteCommandKind.Change;

    /// <summary>PowerShell run on each computer. Return an object ([pscustomobject]@{...}) to get columns; text goes to "Output".</summary>
    public string Script { get; init; } = "";

    public const int MaxScriptLength = 20000;

    public RemoteCommand ToCommand() => new("CUSTOM:" + Name, Name, Description, Kind, Script);

    /// <summary>Problems of the list (structure only; the PowerShell syntax is checked on Windows by the window).</summary>
    public static IReadOnlyList<string> Validate(IReadOnlyList<CustomRemoteCommand> commands)
    {
        var problems = new List<string>();
        var names = new HashSet<string>(RemoteCommands.All.Select(c => c.Title), StringComparer.OrdinalIgnoreCase);
        foreach (var c in commands)
        {
            var label = "Command '" + c.Name + "': ";
            if (c.Name.Trim().Length == 0)
            {
                problems.Add("A custom command has no name.");
                continue;
            }

            if (!names.Add(c.Name.Trim()))
            {
                problems.Add(label + "the name is repeated (or is the name of a built-in command).");
            }

            if (c.Script.Trim().Length == 0)
            {
                problems.Add(label + "the script is empty.");
            }
            else if (c.Script.Length > MaxScriptLength)
            {
                problems.Add(label + "the script is longer than 20000 characters.");
            }

            if (!Enum.IsDefined(c.Kind))
            {
                problems.Add(label + "invalid kind.");
            }
        }

        return problems;
    }
}

/// <summary>
/// The PowerShell syntax check run on the operator's computer (powershell.exe, with the official parser). The
/// script arrives on standard input and is not run: only parsed.
/// </summary>
public static class PowerShellSyntax
{
    public const string Checker = """
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        $s = [Console]::In.ReadToEnd()
        $tokens = $null
        $errors = $null
        [void][System.Management.Automation.Language.Parser]::ParseInput($s, [ref]$tokens, [ref]$errors)
        ConvertTo-Json -InputObject @($errors | ForEach-Object { 'Line {0}: {1}' -f $_.Extent.StartLineNumber, $_.Message }) -Compress
        """;

    public static string EncodedChecker => Convert.ToBase64String(Encoding.Unicode.GetBytes(Checker));

    /// <summary>The errors printed by <see cref="Checker"/> (empty = the script is well written).</summary>
    public static IReadOnlyList<string> ParseErrors(string output)
    {
        var json = output.Trim();
        if (json.Length == 0 || json == "null")
        {
            return [];
        }

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind switch
        {
            JsonValueKind.Array => [.. doc.RootElement.EnumerateArray().Select(e => e.GetString() ?? "")],
            JsonValueKind.String => [doc.RootElement.GetString() ?? ""],
            _ => [],
        };
    }
}

/// <summary>Result of one computer.</summary>
public sealed record RemoteResult(string Computer, string Status, IReadOnlyList<KeyValuePair<string, string>> Values, string Error)
{
    public const string Ok = "OK";
    public const string Failed = "FAILED";
    public const string Timeout = "TIMEOUT";
    public const string NotRun = "NOT_RUN";

    public string? Value(string name) => Values.FirstOrDefault(v => string.Equals(v.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
}

/// <summary>Builds what is sent to PowerShell and reads what comes back. Pure: no process, no network.</summary>
public static partial class RemoteScripts
{
    public const int MaxMessageLength = 200;
    public const int MaxDelaySeconds = 86400;

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,63}(\.[A-Za-z0-9-]{1,63})*$")]
    private static partial Regex HostName();

    /// <summary>Only plain DNS names reach PowerShell (they come from AD, but are checked anyway).</summary>
    public static bool IsValidComputer(string? name) => !string.IsNullOrEmpty(name) && name.Length <= 253 && HostName().IsMatch(name);

    /// <summary>The message for the user: no control characters, at most 200 characters, quotes doubled for PowerShell.</summary>
    public static string SafeMessage(string? message)
    {
        var clean = new string([.. (message ?? "").Where(c => !char.IsControl(c))]).Trim();
        if (clean.Length > MaxMessageLength)
        {
            clean = clean[..MaxMessageLength];
        }

        return clean.Replace("'", "''", StringComparison.Ordinal).Replace("‘", "''", StringComparison.Ordinal).Replace("’", "''", StringComparison.Ordinal);
    }

    /// <summary>The script of the command with its parameters filled in (delay clamped, message escaped).</summary>
    public static string Render(RemoteCommand command, int delaySeconds, string message) =>
        command.Script
            .Replace("{delay}", Math.Clamp(delaySeconds, 0, MaxDelaySeconds).ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{message}", SafeMessage(message), StringComparison.Ordinal);

    /// <summary>
    /// The fixed bootstrap passed with -EncodedCommand. Everything else (computers, script, credential) arrives as
    /// JSON on standard input, so the password never appears in a command line, a file or a log. It runs the script
    /// on every computer with Invoke-Command -AsJob and prints one JSON array: Computer, State, Values, Error.
    /// </summary>
    public const string Bootstrap = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        $p = [Console]::In.ReadToEnd() | ConvertFrom-Json
        $sb = [scriptblock]::Create($p.Script)
        $a = @{ ComputerName = @($p.Computers); ScriptBlock = $sb; AsJob = $true; ThrottleLimit = [int]$p.Throttle }
        if ($p.UseSsl) { $a.UseSSL = $true }
        if ([int]$p.Port -gt 0) { $a.Port = [int]$p.Port }
        if ($p.User) {
            $a.Credential = New-Object System.Management.Automation.PSCredential($p.User, (ConvertTo-SecureString $p.Password -AsPlainText -Force))
        }
        $p.Password = $null
        $a.SessionOption = New-PSSessionOption -OpenTimeout 15000 -OperationTimeout ([int]$p.Timeout * 1000)
        $job = Invoke-Command @a
        $null = Wait-Job $job -Timeout ([int]$p.Timeout)
        $out = foreach ($c in $job.ChildJobs) {
            $values = [ordered]@{}
            $lines = @()
            $err = ''
            try {
                foreach ($d in @(Receive-Job $c -ErrorAction Stop)) {
                    if ($null -eq $d) { continue }
                    if ($d -is [string] -or $d -is [ValueType]) { $lines += "$d"; continue }
                    foreach ($prop in $d.PSObject.Properties) {
                        if ($prop.Name -notin 'PSComputerName', 'RunspaceId', 'PSShowComputerName', 'PSSourceJobInstanceId') { $values[$prop.Name] = "$($prop.Value)" }
                    }
                }
            } catch { $err = $_.Exception.Message }
            if ($lines.Count) {
                $text = ($lines -join ' | ')
                if ($text.Length -gt 4000) { $text = $text.Substring(0, 4000) + '...' }
                $values['Output'] = $text
            }
            if (-not $err -and $c.JobStateInfo.Reason) { $err = $c.JobStateInfo.Reason.Message }
            [pscustomobject]@{ Computer = $c.Location; State = "$($c.State)"; Values = $values; Error = $err }
        }
        Stop-Job $job -ErrorAction SilentlyContinue
        Remove-Job $job -Force -ErrorAction SilentlyContinue
        ConvertTo-Json -InputObject @($out) -Depth 4 -Compress
        """;

    /// <summary>The -EncodedCommand argument (UTF-16LE base64, as powershell.exe expects).</summary>
    public static string EncodedBootstrap => Convert.ToBase64String(Encoding.Unicode.GetBytes(Bootstrap));

    /// <summary>What goes to standard input. Contains the password when an account was typed: never log it.</summary>
    public static string Payload(IReadOnlyList<string> computers, string script, int throttle, int timeoutSeconds, bool useSsl, int port, string? user, string? password)
    {
        if (computers.Count == 0 || computers.Any(c => !IsValidComputer(c)))
        {
            throw new ArgumentException("Invalid computer name.", nameof(computers));
        }

        return JsonSerializer.Serialize(new
        {
            Computers = computers,
            Script = script,
            Throttle = Math.Clamp(throttle, 1, 256),
            Timeout = Math.Clamp(timeoutSeconds, 10, 3600),
            UseSsl = useSsl,
            Port = port,
            User = string.IsNullOrEmpty(user) ? null : user,
            Password = string.IsNullOrEmpty(user) ? null : password,
        });
    }

    /// <summary>
    /// Reads the JSON printed by the bootstrap. Computers that did not appear (the run was stopped or PowerShell
    /// failed before) are reported as NOT_RUN, so every requested computer has a line.
    /// </summary>
    public static IReadOnlyList<RemoteResult> Parse(string output, IReadOnlyList<string> requested)
    {
        var results = new List<RemoteResult>();
        var json = output.Trim();
        if (json.Length > 0)
        {
            using var doc = JsonDocument.Parse(json[json.IndexOfAny(['[', '{'])..]);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : [doc.RootElement];
            foreach (var item in items)
            {
                var computer = Str(item, "Computer");
                var state = Str(item, "State");
                var error = Str(item, "Error");
                var values = new List<KeyValuePair<string, string>>();
                if (item.TryGetProperty("Values", out var v) && v.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in v.EnumerateObject())
                    {
                        values.Add(new(p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.ToString()));
                    }
                }

                var status = state switch
                {
                    "Completed" when error.Length == 0 => RemoteResult.Ok,
                    "Running" or "NotStarted" or "Blocked" or "Stopped" => RemoteResult.Timeout,
                    _ => RemoteResult.Failed,
                };
                results.Add(new RemoteResult(computer, status, values, error));
            }
        }

        foreach (var c in requested.Where(c => !results.Any(r => string.Equals(r.Computer, c, StringComparison.OrdinalIgnoreCase))))
        {
            results.Add(new RemoteResult(c, RemoteResult.NotRun, [], ""));
        }

        return [.. results.OrderBy(r => r.Computer, StringComparer.OrdinalIgnoreCase)];
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
