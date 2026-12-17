using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Deckside.Core.Directory;
using Deckside.Core.Localization;
using Deckside.Core.Remote;
using Deckside.Core.Security;
using Deckside.Core.Settings;
using Deckside.Core.Time;
using Deckside.Directory;
using Deckside.Reports;

namespace Deckside.Operations;

/// <summary>Runs the PowerShell that does the remoting. The real one starts powershell.exe; tests use a fake.</summary>
public interface IRemoteRunner
{
    /// <summary>Runs the bootstrap with <paramref name="payload"/> on standard input and returns standard output.</summary>
    string Run(string payload, CancellationToken cancellation);
}

/// <summary>Windows PowerShell 5.1 (present in every supported Windows), started by its full path.</summary>
[SupportedOSPlatform("windows")]
public sealed class PowerShellRunner : IRemoteRunner
{
    public static string Executable => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    public string Run(string payload, CancellationToken cancellation) => Run(RemoteScripts.EncodedBootstrap, payload, cancellation);

    /// <summary>
    /// Checks the PowerShell syntax of <paramref name="script"/> on this computer, without running it.
    /// Returns the errors (empty = well written).
    /// </summary>
    public static IReadOnlyList<string> CheckSyntax(string script) =>
        PowerShellSyntax.ParseErrors(Run(PowerShellSyntax.EncodedChecker, script, CancellationToken.None));

    private static string Run(string encodedCommand, string input, CancellationToken cancellation)
    {
        var info = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", encodedCommand })
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("powershell.exe could not be started.");
        using var stop = cancellation.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
        });
        var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var errors = process.StandardError.ReadToEndAsync(CancellationToken.None);
        process.StandardInput.Write(input);
        process.StandardInput.Close();
        process.WaitForExit();
        cancellation.ThrowIfCancellationRequested();
        var text = output.Result;
        if (process.ExitCode != 0 && text.Trim().Length == 0)
        {
            throw new InvalidOperationException("PowerShell: " + errors.Result.Trim());
        }

        return text;
    }
}

/// <summary>A computer that can be chosen, as read from its OU.</summary>
public sealed record RemoteTarget(string Name, string Host, string Dn, string OperatingSystem, DateTimeOffset? LastLogon, bool Enabled);

/// <summary>Remote commands on the computers of an OU (inside the master OU), with a record of every run.</summary>
public static class RemoteCommandOperation
{
    public static readonly IReadOnlyList<string> Attributes = ["cn", "dNSHostName", "operatingSystem", "lastLogonTimestamp", "userAccountControl", "objectClass", "sAMAccountName"];

    /// <summary>The computers of <paramref name="ou"/> (and its sub-OUs if asked). The OU must be inside the master OU.</summary>
    public static IReadOnlyList<RemoteTarget> Computers(IDirectory directory, AppSettings settings, string ou, bool subOus, CancellationToken cancellation)
    {
        RequireInsideMaster(settings, ou);
        return [.. directory.Search(ou, LdapFilter.Computers, subOus ? SearchDepth.Subtree : SearchDepth.OneLevel, Attributes, cancellation)
            .Where(o => o.IsComputer)
            .Select(o => new RemoteTarget(
                o.Get("cn") ?? o.SamAccountName?.TrimEnd('$') ?? "",
                o.Get("dNSHostName") ?? o.Get("cn") ?? "",
                o.Dn,
                o.Get("operatingSystem") ?? "",
                AdTime.FromFileTime(o.Get("lastLogonTimestamp")),
                !o.AccountControl.HasFlag(UserAccountControl.AccountDisable)))
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <param name="targets">The chosen computers (from <see cref="Computers"/>).</param>
    /// <param name="user">Account typed at login, or null to use the Windows session (Kerberos).</param>
    public static (IReadOnlyList<RemoteResult> Results, string EvidenceFolder) Run(
        IRemoteRunner runner, AppSettings settings, string ou, IReadOnlyList<RemoteTarget> targets, RemoteCommand command,
        int delaySeconds, string message, string @operator, string? user, string? password, IClock clock, Translator t, string evidenceRoot, CancellationToken cancellation)
    {
        RequireInsideMaster(settings, ou);
        var outside = targets.FirstOrDefault(x => !DistinguishedName.IsValid(x.Dn) || !DistinguishedName.IsDescendantOf(x.Dn, ou));
        if (outside is not null)
        {
            throw new DirectoryException("OUTSIDE_SCOPE", outside.Dn);
        }

        var hosts = targets.Select(x => x.Host).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (hosts.Count == 0)
        {
            throw new ArgumentException("No computer was chosen.", nameof(targets));
        }

        var invalid = hosts.FirstOrDefault(h => !RemoteScripts.IsValidComputer(h));
        if (invalid is not null)
        {
            throw new DirectoryException("INVALID_COMPUTER_NAME", invalid);
        }

        var masker = new SecretMasker();
        masker.Register(password);
        var folder = Path.Combine(evidenceRoot, DataPaths.EvidenceFolderName(EvidenceKind.Remote, command.Code, clock));
        System.IO.Directory.CreateDirectory(folder);
        var script = RemoteScripts.Render(command, delaySeconds, message);
        var log = new StringBuilder();
        void Log(string line) => log.Append(clock.UtcNow.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)).Append(' ').Append(masker.Apply(line)).Append(Environment.NewLine);
        Log(t.T("Command: {0} ({1})", command.Code, t.T(command.Title)));
        if (command.Code == RemoteCommands.FreeCode)
        {
            Log(t.T("Free command typed by the operator: Deckside could not validate what it does. The script is saved in script.ps1."));
        }
        Log(t.T("Operator: {0}", @operator));
        Log(t.T("Credential: {0}", string.IsNullOrEmpty(user) ? t.T("Windows session") : user));
        Log(t.T("OU: {0}", ou));
        Log(t.T("Computers: {0}", hosts.Count));
        File.WriteAllText(Path.Combine(folder, "computers.txt"), string.Join(Environment.NewLine, hosts) + Environment.NewLine, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(folder, "script.ps1"), script + Environment.NewLine, new UTF8Encoding(false));

        IReadOnlyList<RemoteResult> results;
        try
        {
            var payload = RemoteScripts.Payload(hosts, script, settings.Remote.ThrottleLimit, settings.Remote.TimeoutSeconds, settings.Remote.UseSsl, settings.Remote.Port, user, password);
            var output = runner.Run(payload, cancellation);
            // Whatever comes back (values, error texts) is masked before it is shown, logged or saved.
            results = [.. RemoteScripts.Parse(masker.Apply(output), hosts)
                .Select(r => r with { Error = masker.Apply(r.Error), Values = [.. r.Values.Select(v => new KeyValuePair<string, string>(v.Key, masker.Apply(v.Value)))] })];
        }
        catch (OperationCanceledException)
        {
            Log(t.T("Stopped by the operator: the computers may or may not have run the command."));
            File.WriteAllText(Path.Combine(folder, "log.txt"), log.ToString(), new UTF8Encoding(false));
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            Log("ERROR " + ex.Message);
            File.WriteAllText(Path.Combine(folder, "log.txt"), log.ToString(), new UTF8Encoding(false));
            throw new DirectoryException("REMOTE_FAILED", masker.Apply(ex.Message), ex);
        }

        foreach (var r in results)
        {
            Log(r.Computer + " " + r.Status + (r.Error.Length > 0 ? " " + r.Error : "") +
                string.Concat(r.Values.Select(v => " | " + v.Key + "=" + v.Value)));
        }

        Log(t.T("OK: {0}  Failed: {1}  Timeout: {2}  Not run: {3}", results.Count(r => r.Status == RemoteResult.Ok), results.Count(r => r.Status == RemoteResult.Failed),
            results.Count(r => r.Status == RemoteResult.Timeout), results.Count(r => r.Status == RemoteResult.NotRun)));
        File.WriteAllText(Path.Combine(folder, "log.txt"), log.ToString(), new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(folder, "results.csv"), Csv(results), new UTF8Encoding(true));
        return (results, folder);
    }

    /// <summary>Results as CSV: computer, status, every value column (union, in order of appearance), error.</summary>
    public static string Csv(IReadOnlyList<RemoteResult> results)
    {
        var columns = Columns(results);
        var sb = new StringBuilder();
        sb.AppendJoin(',', new[] { "Computer", "Status" }.Concat(columns).Append("Error").Select(ReportExport.Csv)).Append("\r\n");
        foreach (var r in results)
        {
            sb.AppendJoin(',', new[] { r.Computer, r.Status }.Concat(columns.Select(c => r.Value(c) ?? "")).Append(r.Error).Select(ReportExport.Csv)).Append("\r\n");
        }

        return sb.ToString();
    }

    public static IReadOnlyList<string> Columns(IReadOnlyList<RemoteResult> results) =>
        [.. results.SelectMany(r => r.Values.Select(v => v.Key)).Distinct(StringComparer.OrdinalIgnoreCase)];

    private static void RequireInsideMaster(AppSettings settings, string ou)
    {
        var master = settings.MasterOU;
        if (!DistinguishedName.IsValid(master))
        {
            throw new DirectoryException("MASTER_OU_NOT_CONFIGURED", "");
        }

        if (!DistinguishedName.IsValid(ou) || !(DistinguishedName.AreEqual(ou, master) || DistinguishedName.IsDescendantOf(ou, master)))
        {
            throw new DirectoryException("OUTSIDE_MASTER_OU", ou);
        }
    }
}
