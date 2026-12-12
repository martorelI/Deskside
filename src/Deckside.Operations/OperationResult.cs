using System.Text;
using System.Text.Json;
using Deckside.Core.Security;

namespace Deckside.Operations;

/// <summary>How an operation ended. <see cref="Status"/> is an English code: CREATED, OFFBOARDED, PARTIAL, FAILED.</summary>
public sealed record OperationResult(string Status, string Dn, IReadOnlyList<string> Log, string EvidenceFolder)
{
    public bool Success => Status is "CREATED" or "OFFBOARDED";
}

/// <summary>Writes the evidence of one operation (plan, previous state, log) in its own folder. Secrets are masked.</summary>
internal sealed class Evidence
{
    private readonly List<string> log = [];
    private readonly SecretMasker masker;
    private readonly Action<string>? live;

    public Evidence(string folder, SecretMasker masker, Action<string>? live)
    {
        Folder = folder;
        this.masker = masker;
        this.live = live;
        System.IO.Directory.CreateDirectory(folder);
    }

    public string Folder { get; }

    public IReadOnlyList<string> Lines => log;

    public void Log(string level, string text)
    {
        var line = DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " [" + level + "] " + masker.Apply(text);
        log.Add(line);
        live?.Invoke(line);
    }

    public void Write(string name, string content) =>
        File.WriteAllText(Path.Combine(Folder, name), masker.Apply(content), new UTF8Encoding(false));

    public void WriteJson(string name, object value) =>
        Write(name, JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

    public void Close() => Write("log.txt", string.Join(Environment.NewLine, log) + Environment.NewLine);
}
