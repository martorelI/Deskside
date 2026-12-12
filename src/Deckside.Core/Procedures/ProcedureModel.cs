using System.Globalization;
using Deckside.Core.Expressions;

namespace Deckside.Core.Procedures;

public enum Uniqueness
{
    /// <summary>Not checked.</summary>
    None,

    /// <summary>Checked in the whole domain; if taken, the plan shows a warning but can run.</summary>
    Warn,

    /// <summary>Checked in the whole domain; if taken (and no fallback is free), the plan cannot run.</summary>
    Error,
}

/// <summary>A field of the "new user" form, defined in the settings.</summary>
public sealed record FormField
{
    /// <summary>Name used in the expressions (letters, digits, _). E.g. <c>given</c>, <c>employeeNumber</c>.</summary>
    public string Key { get; init; } = "";

    /// <summary>Text shown next to the box.</summary>
    public string Label { get; init; } = "";

    public bool Required { get; init; }

    /// <summary>Regular expression the value must match (e.g. <c>^\d+$</c> for digits only). Empty = anything.</summary>
    public string Pattern { get; init; } = "";

    /// <summary>Message shown when <see cref="Pattern"/> does not match.</summary>
    public string PatternMessage { get; init; } = "";

    /// <summary>Fixed list: the form shows a list instead of a box.</summary>
    public IReadOnlyList<string> Choices { get; init; } = [];

    /// <summary>Attribute that must not hold this value anywhere in the domain (e.g. <c>employeeNumber</c>). Empty = not checked.</summary>
    public string UniqueAttribute { get; init; } = "";

    public string Default { get; init; } = "";
}

/// <summary>A sequential account name the operator can choose (e.g. "Staff" → <c>U1{seq:3}</c>).</summary>
public sealed record AccountPattern
{
    public string Label { get; init; } = "";

    public string Pattern { get; init; } = "";

    public long FirstNumber { get; init; } = 1;
}

/// <summary>How one attribute of a new user is built.</summary>
public sealed record AttributeRule
{
    /// <summary>LDAP attribute (<c>givenName</c>, <c>mail</c>, <c>extensionAttribute1</c>, <c>c</c>...).</summary>
    public string Name { get; init; } = "";

    /// <summary>Expression; a fixed text goes in quotes (<c>"Mexico"</c>). An empty result is not written.</summary>
    public string Value { get; init; } = "";

    public Uniqueness Unique { get; init; } = Uniqueness.None;

    /// <summary>Tried in order when the value is taken. <c>$n</c> inside a fallback counts 2, 3... 99.</summary>
    public IReadOnlyList<string> Fallbacks { get; init; } = [];
}

/// <summary>A change on an existing account when it is offboarded.</summary>
public sealed record ChangeRule
{
    public string Name { get; init; } = "";

    public ChangeAction Action { get; init; } = ChangeAction.Set;

    /// <summary>Expression (only for <see cref="ChangeAction.Set"/>). <c>attr("title")</c> reads the current value.</summary>
    public string Value { get; init; } = "";
}

public enum ChangeAction
{
    Set,
    Clear,
}

public enum GroupRemoval
{
    None,

    /// <summary>Only groups that belong to a profile.</summary>
    Managed,

    /// <summary>Every group except protected ones (asked with an explicit check box).</summary>
    All,
}

/// <summary>Evaluation context: form fields, computed values and (offboarding) the current attributes of the account.</summary>
public sealed class ProcedureContext(CultureInfo culture, DateTimeOffset now) : IExpressionContext
{
    private readonly Dictionary<string, string> fields = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> references = new(StringComparer.OrdinalIgnoreCase);
    private Func<string, string?>? attributes;

    public CultureInfo Culture { get; } = culture;

    public DateTimeOffset Now { get; } = now;

    public ProcedureContext WithField(string name, string value)
    {
        fields[name] = value;
        return this;
    }

    public ProcedureContext WithReference(string name, string value)
    {
        references[name] = value;
        return this;
    }

    public ProcedureContext WithAttributes(Func<string, string?> read)
    {
        attributes = read;
        return this;
    }

    public string? Field(string name) => fields.TryGetValue(name, out var v) ? v : null;

    public string? Reference(string name) => references.TryGetValue(name, out var v) ? v : null;

    public string? Attribute(string name) => attributes?.Invoke(name);

    public static bool IsCulture(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return true;
        }

        try
        {
            return CultureInfo.GetCultureInfo(name, predefinedOnly: true) is not null;
        }
        catch (CultureNotFoundException)
        {
            return false;
        }
    }

    public static CultureInfo CultureOrDefault(string? name)
    {
        try
        {
            return string.IsNullOrWhiteSpace(name) ? CultureInfo.GetCultureInfo("es-MX") : CultureInfo.GetCultureInfo(name);
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.GetCultureInfo("es-MX");
        }
    }
}
