namespace Deckside.Core.Remote;

/// <summary>
/// Which computers are ticked, by host name. The list on screen only shows this state; it never keeps its own,
/// so "All", "None", a filter and single clicks always agree.
/// </summary>
public sealed class TargetSelection
{
    private readonly HashSet<string> hosts = new(StringComparer.OrdinalIgnoreCase);

    public int Count => hosts.Count;

    public bool Contains(string host) => hosts.Contains(host);

    /// <summary>Ticks or unticks one computer; returns its new state.</summary>
    public bool Toggle(string host)
    {
        if (!hosts.Remove(host))
        {
            hosts.Add(host);
            return true;
        }

        return false;
    }

    public void Set(string host, bool on)
    {
        if (on)
        {
            hosts.Add(host);
        }
        else
        {
            hosts.Remove(host);
        }
    }

    /// <summary>Applies <paramref name="on"/> to the computers shown (the others keep their state).</summary>
    public void SetShown(IEnumerable<string> shown, Func<string, bool> on)
    {
        foreach (var host in shown)
        {
            Set(host, on(host));
        }
    }

    public void Clear() => hosts.Clear();
}
