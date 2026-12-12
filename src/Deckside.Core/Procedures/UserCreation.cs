using System.Globalization;
using System.Text.RegularExpressions;
using Deckside.Core.Directory;
using Deckside.Core.Expressions;
using Deckside.Core.Naming;
using Deckside.Core.Plans;
using Deckside.Core.Profiles;

namespace Deckside.Core.Procedures;

/// <summary>
/// The "new user" procedure of the settings: which fields the form asks, which sequential account names can
/// be used and how every attribute is built from the fields (expressions). Nothing in it is company specific:
/// each company writes its own in Settings.
/// </summary>
public sealed record UserCreationSettings
{
    /// <summary>Where users are created. Empty = the users OU. Must be inside the users OU.</summary>
    public string TargetOU { get; init; } = "";

    /// <summary>Culture for <c>upper</c>, <c>lower</c>, <c>proper</c> and dates.</summary>
    public string Culture { get; init; } = "es-MX";

    public IReadOnlyList<FormField> Fields { get; init; } =
    [
        new() { Key = "given", Label = "Given name", Required = true },
        new() { Key = "surname", Label = "Surname", Required = true },
        new() { Key = "employeeId", Label = "Employee ID", Pattern = @"^\d*$", PatternMessage = "Digits only", UniqueAttribute = "employeeID" },
        new() { Key = "department", Label = "Department" },
        new() { Key = "title", Label = "Title" },
    ];

    public IReadOnlyList<AccountPattern> AccountPatterns { get; init; } = [new() { Label = "Default", Pattern = "U{seq:5}" }];

    /// <summary>The CN (name of the object in its OU). Its uniqueness is checked in the whole domain.</summary>
    public AttributeRule Cn { get; init; } = new()
    {
        Name = "cn",
        Value = "$displayName",
        Unique = Uniqueness.Error,
        Fallbacks = ["$displayName + \" (\" + $sam + \")\""],
    };

    /// <summary>Written in this order; a rule can use the values of the rules above it as <c>$attributeName</c>.</summary>
    public IReadOnlyList<AttributeRule> Attributes { get; init; } =
    [
        new() { Name = "givenName", Value = "proper(trim(given))" },
        new() { Name = "sn", Value = "proper(trim(surname))" },
        new() { Name = "displayName", Value = "$givenName + \" \" + $sn", Unique = Uniqueness.Warn },
        new()
        {
            Name = "mail", Value = "lower(nospaces(noaccents(first(given)))) + \".\" + lower(nospaces(noaccents(surname))) + \"@\" + $domain",
            Unique = Uniqueness.Error,
            Fallbacks = ["lower(nospaces(noaccents(first(given)))) + \".\" + lower(nospaces(noaccents(surname))) + $n + \"@\" + $domain"],
        },
        new() { Name = "userPrincipalName", Value = "$sam + \"@\" + $domain", Unique = Uniqueness.Error },
        new() { Name = "employeeID", Value = "trim(employeeId)" },
        new() { Name = "department", Value = "trim(department)" },
        new() { Name = "title", Value = "trim(title)" },
    ];

    /// <summary>Initial password typed by the operator (twice) instead of generated.</summary>
    public bool TypedPassword { get; init; }

    public bool MustChangePassword { get; init; } = true;

    /// <summary>Protect the new account from accidental deletion (the check box of the console).</summary>
    public bool ProtectFromDeletion { get; init; }

    /// <summary>Built-in values every expression can use besides the form fields.</summary>
    public static readonly IReadOnlyList<string> BuiltInReferences = ["sam", "domain", "upnSuffix", "ticket"];
}

/// <summary>What the operator filled in the form.</summary>
public sealed record UserCreationRequest
{
    public IReadOnlyDictionary<string, string> Fields { get; init; } = new Dictionary<string, string>();

    /// <summary>Label of the chosen <see cref="AccountPattern"/>; empty = the first one.</summary>
    public string AccountPattern { get; init; } = "";

    /// <summary>Account name typed by the operator instead of the next sequential. Empty = sequential.</summary>
    public string ManualAccount { get; init; } = "";

    public string Ticket { get; init; } = "";

    public IReadOnlyList<string> Profiles { get; init; } = [];
}

/// <summary>Exactly what the procedure will write. Built without changing anything.</summary>
public sealed record UserCreationPlan
{
    public required UserCreationRequest Request { get; init; }

    public string TargetOu { get; init; } = "";

    public string Dn { get; init; } = "";

    public string Cn { get; init; } = "";

    public string SamAccountName { get; init; } = "";

    public SequentialProposal? Sequence { get; init; }

    /// <summary>Attributes of the new object in write order (created disabled: 514).</summary>
    public IReadOnlyList<AttributeChange> Attributes { get; init; } = [];

    /// <summary>Values that must still be free right before writing (rule 7): attribute → value.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> UniqueValues { get; init; } = [];

    public IReadOnlyList<string> GroupsToAdd { get; init; } = [];

    public bool MustChangePassword { get; init; } = true;

    public bool ProtectFromDeletion { get; init; }

    public IReadOnlyList<PlanIssue> Issues { get; init; } = [];

    public bool CanExecute => Issues.All(i => i.Severity != IssueSeverity.Error);

    public string Value(string attribute) =>
        Attributes.FirstOrDefault(a => string.Equals(a.Name, attribute, StringComparison.OrdinalIgnoreCase))?.After.FirstOrDefault() ?? "";
}

public static class UserCreationProcedure
{
    /// <summary>Problems of the procedure itself (shown in Settings; a procedure with problems never runs).</summary>
    public static IReadOnlyList<string> Validate(UserCreationSettings p)
    {
        var problems = new List<string>();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in p.Fields)
        {
            if (!Regex.IsMatch(f.Key, "^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.None, TimeSpan.FromMilliseconds(100)))
            {
                problems.Add("Field '" + f.Key + "': the key must be letters, digits or _ (no spaces).");
            }
            else if (!keys.Add(f.Key))
            {
                problems.Add("Field '" + f.Key + "' is repeated.");
            }

            if (f.Pattern.Length > 0 && !IsRegex(f.Pattern))
            {
                problems.Add("Field '" + f.Key + "': invalid pattern " + f.Pattern);
            }

            if (f.UniqueAttribute.Length > 0 && !WriteRules.IsValidName(f.UniqueAttribute))
            {
                problems.Add("Field '" + f.Key + "': invalid unique attribute " + f.UniqueAttribute);
            }
        }

        if (p.AccountPatterns.Count == 0)
        {
            problems.Add("There is no account pattern.");
        }

        foreach (var a in p.AccountPatterns)
        {
            if (!SequencePattern.TryParse(a.Pattern, out var sp) || sp!.Length > AccountNames.MaxUserSamLength)
            {
                problems.Add("Account pattern '" + a.Label + "': " + a.Pattern + " is not valid (one {seq:N}, up to 20 characters).");
            }
        }

        var known = new HashSet<string>(UserCreationSettings.BuiltInReferences, StringComparer.OrdinalIgnoreCase);
        foreach (var rule in p.Attributes)
        {
            CheckRule(rule, keys, known, problems, isCn: false);
            known.Add(rule.Name);
        }

        CheckRule(p.Cn, keys, known, problems, isCn: true);
        if (!ProcedureContext.IsCulture(p.Culture))
        {
            problems.Add("Unknown culture " + p.Culture);
        }

        return problems;
    }

    private static void CheckRule(AttributeRule rule, HashSet<string> fields, HashSet<string> known, List<string> problems, bool isCn)
    {
        var label = "Attribute '" + rule.Name + "': ";
        if (!isCn)
        {
            if (!WriteRules.IsValidName(rule.Name))
            {
                problems.Add(label + "invalid attribute name.");
                return;
            }

            if (WriteRules.IsForbidden(rule.Name) || WriteRules.IsReserved(rule.Name))
            {
                problems.Add(label + "Deckside never sets this attribute from a procedure.");
                return;
            }

            if (known.Contains(rule.Name) && !UserCreationSettings.BuiltInReferences.Contains(rule.Name, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add(label + "it appears twice.");
            }
        }

        foreach (var (text, isFallback) in new[] { (rule.Value, false) }.Concat(rule.Fallbacks.Select(f => (f, true))))
        {
            if (!Expression.TryParse(text, out var e, out var error))
            {
                problems.Add(label + error);
                continue;
            }

            foreach (var field in e!.Fields.Where(f => !fields.Contains(f)))
            {
                problems.Add(label + "unknown field '" + field + "'.");
            }

            foreach (var r in e.References.Where(r => !known.Contains(r) && !(isFallback && r.Equals("n", StringComparison.OrdinalIgnoreCase))))
            {
                problems.Add(label + "$" + r + " is not defined above.");
            }

            if (e.UsesAttributes)
            {
                problems.Add(label + "attr() is only for offboarding.");
            }
        }
    }

    private static bool IsRegex(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <param name="existingSequence">Accounts that start with the prefix of the chosen pattern (domain-wide).</param>
    public static UserCreationPlan Plan(UserCreationSettings p, UserCreationRequest request, IEnumerable<ExistingName> existingSequence, PlanningContext ctx)
    {
        var t = ctx.T;
        var s = ctx.Settings;
        var issues = new IssueList();
        var plan = new UserCreationPlan { Request = request };
        foreach (var problem in Validate(p))
        {
            issues.Error("PROCEDURE_INVALID", t.T("The new-user procedure of the settings has a problem: {0}", problem));
        }

        var targetOu = p.TargetOU.Length > 0 ? p.TargetOU : s.UsersOU;
        if (!ctx.Scope.IsConfigured(ScopeArea.Users))
        {
            issues.Error("OU_NOT_CONFIGURED", t.T("The users OU is not configured (or it is outside the master OU)."));
        }
        else if (!ctx.Scope.IsValidTarget(ScopeArea.Users, targetOu))
        {
            issues.Error("OUTSIDE_SCOPE", t.T("The target OU is outside the users OU: {0}", targetOu));
        }

        if (s.RequireTicket && string.IsNullOrWhiteSpace(request.Ticket))
        {
            issues.Error("TICKET_REQUIRED", t.T("The ticket is required."));
        }

        // ---- form fields ----
        var culture = ProcedureContext.CultureOrDefault(p.Culture);
        var context = new ProcedureContext(culture, ctx.Clock.UtcNow);
        foreach (var f in p.Fields)
        {
            var value = (request.Fields.TryGetValue(f.Key, out var v) ? v : f.Default)?.Trim() ?? "";
            context.WithField(f.Key, value);
            var label = f.Label.Length > 0 ? f.Label : f.Key;
            if (value.Length == 0)
            {
                if (f.Required)
                {
                    issues.Error("FIELD_REQUIRED", t.T("{0} is required.", label));
                }

                continue;
            }

            if (f.Choices.Count > 0 && !f.Choices.Contains(value, StringComparer.OrdinalIgnoreCase))
            {
                issues.Error("FIELD_NOT_IN_LIST", t.T("{0}: choose a value of the list.", label));
            }

            if (f.Pattern.Length > 0 && IsRegex(f.Pattern) && !Regex.IsMatch(value, f.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)))
            {
                issues.Error("FIELD_INVALID", t.T("{0}: {1}", label, f.PatternMessage.Length > 0 ? f.PatternMessage : t.T("the value does not have the expected format.")));
            }

            if (f.UniqueAttribute.Length > 0 && WriteRules.IsValidName(f.UniqueAttribute) && ctx.Checker.IsValueTaken(f.UniqueAttribute, value))
            {
                issues.Error("FIELD_TAKEN", t.T("{0} '{1}' is already used by another object ({2}).", label, value, f.UniqueAttribute));
            }
        }

        if (issues.HasErrors)
        {
            return plan with { TargetOu = targetOu, Issues = issues.Items };
        }

        // ---- account (sAMAccountName) ----
        string sam;
        SequentialProposal? sequence = null;
        var pattern = p.AccountPatterns.FirstOrDefault(a => string.Equals(a.Label, request.AccountPattern, StringComparison.OrdinalIgnoreCase)) ?? p.AccountPatterns[0];
        if (request.ManualAccount.Trim().Length > 0)
        {
            sam = request.ManualAccount.Trim().ToUpperInvariant();
            if (AccountNames.UserSamProblems(sam).Count > 0)
            {
                issues.Error("SAM_INVALID", t.T("Invalid account name: {0}", sam));
            }
            else if (ctx.Checker.IsSamAccountNameTaken(sam))
            {
                issues.Error("SAM_TAKEN", t.T("The account {0} already exists in the domain.", sam));
            }
        }
        else
        {
            try
            {
                sequence = Sequential.Next(SequencePattern.Parse(pattern.Pattern), pattern.FirstNumber, existingSequence, ctx.Checker.IsSamAccountNameTaken);
                sam = sequence.Name;
                issues.Info("SEQUENCE_PREVIOUS", sequence.Previous is null
                    ? t.T("No account of the pattern {0} exists yet; starting at {1}.", pattern.Pattern, sam)
                    : t.T("The last number was {0} ({1}).", sequence.Previous.Name, sequence.Previous.Dn));
                if (sequence.SkippedTaken > 0)
                {
                    issues.Warning("SEQUENCE_SKIPPED", t.T("{0} numbers were already taken and were skipped.", sequence.SkippedTaken));
                }
            }
            catch (NamingException)
            {
                issues.Error("SEQUENCE_EXHAUSTED", t.T("There are no more numbers in the pattern {0}.", pattern.Pattern));
                return plan with { TargetOu = targetOu, Issues = issues.Items };
            }
        }

        context.WithReference("sam", sam).WithReference("domain", ctx.MailDomain).WithReference("upnSuffix", ctx.UpnSuffix).WithReference("ticket", request.Ticket.Trim());

        // ---- attributes, in order ----
        var attributes = new List<AttributeChange>();
        var unique = new List<KeyValuePair<string, string>>();
        foreach (var rule in p.Attributes)
        {
            var value = Resolve(rule, context, ctx, issues, t);
            if (value.Length == 0)
            {
                continue;
            }

            context.WithReference(rule.Name, value);
            attributes.Add(AttributeChange.Set(rule.Name, value));
            if (rule.Unique != Uniqueness.None)
            {
                unique.Add(new(rule.Name, value));
            }
        }

        // ---- CN and DN ----
        var cn = Resolve(p.Cn with { Name = "cn" }, context, ctx, issues, t);
        if (cn.Length == 0)
        {
            issues.Error("CN_EMPTY", t.T("The name (CN) of the new account is empty."));
        }
        else if (cn.Length > AccountNames.MaxCnLength)
        {
            issues.Error("CN_TOO_LONG", t.T("{0} is longer than {1} characters.", "CN", AccountNames.MaxCnLength));
        }

        var dn = cn.Length > 0 && DistinguishedName.IsValid(targetOu) ? DistinguishedName.Child("CN", cn, targetOu) : "";
        if (dn.Length > 0 && ctx.Checker.IsDnTaken(dn))
        {
            issues.Error("DN_TAKEN", t.T("An object already exists with the DN {0}", dn));
        }

        var groups = ctx.CheckGroupsToAdd(ctx.GroupsOfProfiles(request.Profiles, ProfileTarget.User, issues), issues);
        var all = new List<AttributeChange>
        {
            AttributeChange.Set("objectClass", "user"),
            AttributeChange.Set("cn", cn),
            AttributeChange.Set("sAMAccountName", sam),
        };
        all.AddRange(attributes);
        all.Add(AttributeChange.Set("userAccountControl", AccountControlValues.NewUserDisabled.ToString(CultureInfo.InvariantCulture)));
        unique.Add(new("sAMAccountName", sam));
        unique.Add(new("cn", cn));

        return plan with
        {
            TargetOu = DistinguishedName.IsValid(targetOu) ? DistinguishedName.Normalize(targetOu) : targetOu,
            Dn = dn,
            Cn = cn,
            SamAccountName = sam,
            Sequence = sequence,
            Attributes = all,
            UniqueValues = unique,
            GroupsToAdd = groups,
            MustChangePassword = p.MustChangePassword,
            ProtectFromDeletion = p.ProtectFromDeletion,
            Issues = issues.Items,
        };
    }

    /// <summary>Evaluates a rule; when its value is taken, tries the fallbacks (<c>$n</c> = 2..99).</summary>
    private static string Resolve(AttributeRule rule, ProcedureContext context, PlanningContext ctx, IssueList issues, Localization.Translator t)
    {
        string Eval(string text)
        {
            try
            {
                return Expression.Parse(text).Evaluate(context).Trim();
            }
            catch (ExpressionException ex)
            {
                issues.Error("EXPRESSION_FAILED", t.T("{0}: {1}", rule.Name, ex.Message));
                return "";
            }
        }

        bool Taken(string value) => rule.Name.ToLowerInvariant() switch
        {
            "cn" => ctx.Checker.IsCnTaken(value),
            "mail" => ctx.Checker.IsMailTaken(value),
            "userprincipalname" => ctx.Checker.IsUpnTaken(value),
            _ => ctx.Checker.IsValueTaken(rule.Name, value),
        };

        var first = Eval(rule.Value);
        if (rule.Unique == Uniqueness.None || first.Length == 0 || !Taken(first))
        {
            return first;
        }

        foreach (var fallback in rule.Fallbacks)
        {
            var numbered = Expression.TryParse(fallback, out var e, out _) && e!.References.Contains("n", StringComparer.OrdinalIgnoreCase);
            foreach (var n in numbered ? Enumerable.Range(2, 98) : [0])
            {
                if (numbered)
                {
                    context.WithReference("n", n.ToString(CultureInfo.InvariantCulture));
                }

                var candidate = Eval(fallback);
                if (candidate.Length > 0 && !Taken(candidate))
                {
                    issues.Warning("VALUE_FALLBACK", t.T("{0}: '{1}' was taken; using '{2}'.", rule.Name, first, candidate));
                    return candidate;
                }
            }
        }

        if (rule.Unique == Uniqueness.Error)
        {
            issues.Error("VALUE_TAKEN", t.T("{0}: '{1}' already exists in the domain (possible namesake).", rule.Name, first));
        }
        else
        {
            issues.Warning("VALUE_TAKEN", t.T("{0}: '{1}' already exists in the domain (possible namesake).", rule.Name, first));
        }

        return first;
    }
}
