using System.Globalization;
using Deckside.Core.Directory;
using Deckside.Core.Expressions;
using Deckside.Core.Naming;
using Deckside.Core.Procedures;
using Deckside.Core.Settings;

namespace Deckside.Core.Plans;

public sealed record OffboardingRequest
{
    public string Reason { get; init; } = "";

    public string Ticket { get; init; } = "";

    /// <summary>Who runs it (the account the directory reports for the operator).</summary>
    public required string Operator { get; init; }

    /// <summary>Remove the groups that belong to profiles (managed groups).</summary>
    public bool RemoveManagedGroups { get; init; }

    /// <summary>Explicit check box: also remove every other group (never protected ones nor the primary group).</summary>
    public bool RemoveAllGroups { get; init; }
}

/// <summary>
/// Exactly what "Disable and move" will do to one account, with the previous state so the record can be used
/// to revert it (security rule 8). What changes besides disabling and moving comes from the offboarding
/// procedure of the settings.
/// </summary>
public sealed record OffboardingPlan
{
    public required OffboardingRequest Request { get; init; }

    public required string SourceDn { get; init; }

    public string SamAccountName { get; init; } = "";

    public string SourceOu { get; init; } = "";

    public string TargetOu { get; init; } = "";

    public string NewDn { get; init; } = "";

    public int AccountControlBefore { get; init; }

    public int AccountControlAfter { get; init; }

    public string DescriptionBefore { get; init; } = "";

    public string DescriptionAfter { get; init; } = "";

    /// <summary>Attribute changes of the procedure (before → after; an empty "after" clears the attribute).</summary>
    public IReadOnlyList<AttributeChange> Changes { get; init; } = [];

    /// <summary>Every group the account had (memberOf), saved in the record.</summary>
    public IReadOnlyList<string> GroupsBefore { get; init; } = [];

    public IReadOnlyList<string> GroupsToRemove { get; init; } = [];

    public bool Disable { get; init; } = true;

    /// <summary>The account is protected from accidental deletion and the protection is removed to move it.</summary>
    public bool UnprotectFirst { get; init; }

    /// <summary>The protection is set after the move.</summary>
    public bool ProtectAfter { get; init; }

    public IReadOnlyList<PlanIssue> Issues { get; init; } = [];

    public bool CanExecute => Issues.All(i => i.Severity != IssueSeverity.Error);
}

public static class OffboardingPlanner
{
    /// <summary>Fields the offboarding expressions can use; <c>$sam</c> and <c>$domain</c> are built in.</summary>
    public static readonly IReadOnlyList<string> Fields = ["ticket", "reason", "operator"];

    public static readonly IReadOnlyList<string> References = ["sam", "domain"];

    /// <summary>Attributes to read from the account before planning (base ones, the changed ones and those read with attr()).</summary>
    public static IReadOnlyList<string> AttributesToRead(OffboardingSettings s)
    {
        var names = new List<string> { "objectClass", "sAMAccountName", "displayName", "cn", "title", "description", "userAccountControl", "memberOf", "adminCount", "objectSid", "manager" };
        foreach (var rule in s.Changes)
        {
            names.Add(rule.Name);
            if (Expression.TryParse(rule.Value, out var e, out _))
            {
                names.AddRange(e!.AttributeNames);
            }
        }

        return [.. names.Where(WriteRules.IsValidName).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Problems of the offboarding procedure itself (shown in Settings; with problems it never runs).</summary>
    public static IReadOnlyList<string> Validate(OffboardingSettings s)
    {
        var problems = new List<string>();
        foreach (var rule in s.Changes)
        {
            var label = "Change '" + rule.Name + "': ";
            if (!WriteRules.IsValidName(rule.Name))
            {
                problems.Add(label + "invalid attribute name.");
                continue;
            }

            if (WriteRules.IsForbidden(rule.Name) || WriteRules.IsReserved(rule.Name))
            {
                problems.Add(label + "Deckside never changes this attribute from a procedure.");
                continue;
            }

            if (rule.Action == ChangeAction.Clear)
            {
                continue;
            }

            if (!Expression.TryParse(rule.Value, out var e, out var error))
            {
                problems.Add(label + error);
                continue;
            }

            problems.AddRange(e!.Fields.Where(f => !Fields.Contains(f, StringComparer.OrdinalIgnoreCase)).Select(f => label + "unknown field '" + f + "' (use ticket, reason, operator)."));
            problems.AddRange(e.References.Where(r => !References.Contains(r, StringComparer.OrdinalIgnoreCase)).Select(r => label + "$" + r + " is not defined (use $sam or $domain)."));
        }

        foreach (var (key, ou) in new[] { ("SearchBase", s.SearchBase), ("TargetOU", s.TargetOU) })
        {
            if (ou.Length > 0 && !DistinguishedName.IsValid(ou))
            {
                problems.Add(key + ": invalid DN " + ou);
            }
        }

        if (!ProcedureContext.IsCulture(s.Culture))
        {
            problems.Add("Unknown culture " + s.Culture);
        }

        return problems;
    }

    /// <summary>
    /// What is missing for an offboarding to be possible, each problem with the OU it is about: the master OU,
    /// where accounts are looked for (search base or users OU) and where they go (target OU or disabled OU).
    /// Empty when everything is in place. Shown when the page opens and as plan errors.
    /// </summary>
    public static IReadOnlyList<string> ScopeProblems(AppSettings s, Localization.Translator t)
    {
        var scope = new Scope(s);
        var o = s.Offboarding;
        var problems = new List<string>();
        if (!scope.IsMasterConfigured)
        {
            problems.Add(t.T("The master OU is not configured."));
            return problems;
        }

        bool InsideOrMaster(string dn) => DistinguishedName.IsValid(dn) && (DistinguishedName.AreEqual(dn, s.MasterOU) || scope.IsInsideMaster(dn));

        if (o.SearchBase.Length > 0)
        {
            if (!InsideOrMaster(o.SearchBase))
            {
                problems.Add(t.T("The search base of the offboarding procedure is not inside the master OU ({0}): {1}", s.MasterOU, o.SearchBase));
            }
        }
        else if (!scope.IsConfigured(ScopeArea.Users))
        {
            problems.Add(t.T("The users OU is not configured (or it is outside the master OU)."));
        }

        if (o.TargetOU.Length > 0)
        {
            if (!DistinguishedName.IsValid(o.TargetOU) || !scope.IsInsideMaster(o.TargetOU))
            {
                problems.Add(t.T("The target OU of the offboarding procedure is not inside the master OU ({0}): {1}", s.MasterOU, o.TargetOU));
            }
        }
        else if (!scope.IsConfigured(ScopeArea.Disabled))
        {
            problems.Add(s.DisabledOU.Length == 0
                ? t.T("There is no destination for offboarded accounts: set \"Disabled OU\" in Settings or \"TargetOU\" in the offboarding procedure.")
                : t.T("The disabled OU is not inside the master OU ({0}): {1}", s.MasterOU, s.DisabledOU));
        }

        return problems;
    }

    /// <param name="user">The account as read right now (with <see cref="AttributesToRead"/>).</param>
    /// <param name="groups">The groups in its <c>memberOf</c>, read from the directory (to know which are protected).</param>
    /// <param name="protectedFromDeletion">Whether the account is protected from accidental deletion now.</param>
    public static OffboardingPlan Plan(DirectoryObject user, IReadOnlyList<DirectoryObject> groups, OffboardingRequest request, PlanningContext ctx, bool protectedFromDeletion = false)
    {
        var t = ctx.T;
        var s = ctx.Settings;
        var o = s.Offboarding;
        var issues = new IssueList();
        var sam = user.SamAccountName ?? "";
        var plan = new OffboardingPlan { Request = request, SourceDn = user.Dn, SamAccountName = sam };

        foreach (var problem in Validate(o))
        {
            issues.Error("PROCEDURE_INVALID", t.T("The offboarding procedure of the settings has a problem: {0}", problem));
        }

        if (!user.IsUser)
        {
            issues.Error("NOT_A_USER", t.T("{0} is not a user account.", user.Dn));
        }

        if (ProtectedObjects.IsProtectedAccount(user))
        {
            issues.Error("PROTECTED_ACCOUNT", t.T("Protected account (adminCount or built-in), Deckside never changes it: {0}", user.Dn));
        }

        var targetOu = o.TargetOU.Length > 0 ? o.TargetOU : s.DisabledOU;
        var searchBase = o.SearchBase.Length > 0 ? o.SearchBase : "";
        var scopeProblems = ScopeProblems(s, t);
        foreach (var problem in scopeProblems)
        {
            issues.Error("OU_NOT_CONFIGURED", problem);
        }

        if (scopeProblems.Count > 0)
        {
            // Already reported, one error per missing piece.
        }
        else if (DistinguishedName.IsChildOf(user.Dn, targetOu))
        {
            issues.Error("ALREADY_OFFBOARDED", t.T("The account is already in the disabled OU."));
        }
        else if (!ctx.Scope.IsInsideMaster(user.Dn) ||
                 (searchBase.Length > 0 ? !DistinguishedName.IsDescendantOf(user.Dn, searchBase) : !ctx.Scope.Contains(ScopeArea.Users, user.Dn)))
        {
            issues.Error("OUTSIDE_SCOPE", t.T("The account is outside the users OU, it can be read but not changed: {0}", user.Dn));
        }

        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            issues.Error("REASON_REQUIRED", t.T("The reason is required."));
        }

        if (s.RequireTicket && string.IsNullOrWhiteSpace(request.Ticket))
        {
            issues.Error("TICKET_REQUIRED", t.T("The ticket is required."));
        }

        if (protectedFromDeletion && !o.UnprotectToMove)
        {
            issues.Error("PROTECTED_FROM_DELETION", t.T("The account is protected from accidental deletion and cannot be moved. Enable \"Unprotect to move\" in the offboarding settings."));
        }

        if (issues.HasErrors)
        {
            return plan with { Issues = issues.Items };
        }

        var uacBefore = user.GetInt32("userAccountControl") ?? AccountControlValues.UserEnabled;
        var uacAfter = o.Disable ? uacBefore | (int)UserAccountControl.AccountDisable : uacBefore;
        if (o.Disable && uacBefore == uacAfter)
        {
            issues.Warning("ALREADY_DISABLED", t.T("The account was already disabled; it is only moved."));
        }

        // Description (simple pattern, kept for compatibility) and the attribute changes of the procedure.
        var descriptionBefore = user.Get("description") ?? "";
        var today = ctx.Clock.UtcNow.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var descriptionAfter = o.DescriptionPattern.Length == 0 ? descriptionBefore : NameNormalizer.Clean(PatternTemplate.Render(o.DescriptionPattern, token => token switch
        {
            "date" => today,
            "ticket" => NameNormalizer.Clean(request.Ticket),
            "reason" => NameNormalizer.Clean(request.Reason),
            "operator" => request.Operator,
            "previous" => descriptionBefore,
            _ => null,
        }));
        if (descriptionAfter.Length > 1024)
        {
            descriptionAfter = descriptionAfter[..1024];
        }

        var context = new ProcedureContext(ProcedureContext.CultureOrDefault(o.Culture), ctx.Clock.UtcNow)
            .WithField("ticket", NameNormalizer.Clean(request.Ticket))
            .WithField("reason", NameNormalizer.Clean(request.Reason))
            .WithField("operator", request.Operator)
            .WithReference("sam", sam)
            .WithReference("domain", ctx.MailDomain)
            .WithAttributes(user.Get);
        var changes = new List<AttributeChange>();
        foreach (var rule in o.Changes)
        {
            var before = user.GetAll(rule.Name);
            if (rule.Action == ChangeAction.Clear)
            {
                if (before.Count > 0)
                {
                    changes.Add(new AttributeChange(rule.Name, before, []));
                }

                continue;
            }

            string value;
            try
            {
                value = Expression.Parse(rule.Value).Evaluate(context).Trim();
            }
            catch (ExpressionException ex)
            {
                issues.Error("EXPRESSION_FAILED", t.T("{0}: {1}", rule.Name, ex.Message));
                continue;
            }

            if (value.Length == 0 ? before.Count > 0 : !(before.Count == 1 && before[0] == value))
            {
                changes.Add(new AttributeChange(rule.Name, before, value.Length == 0 ? [] : [value]));
            }
        }

        var rdn = DistinguishedName.FirstRdn(user.Dn);
        var newDn = DistinguishedName.Child(rdn.Type, rdn.Value, targetOu);
        if (ctx.Checker.IsDnTaken(newDn))
        {
            issues.Error("DN_TAKEN", t.T("An object already exists with the DN {0}", newDn));
        }

        // Groups: protected ones are never touched; without the check box only managed groups are removed.
        var groupsBefore = user.GetAll("memberOf").Select(DistinguishedName.Normalize).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var toRemove = new List<string>();
        if (request.RemoveManagedGroups || request.RemoveAllGroups)
        {
            foreach (var dn in groupsBefore)
            {
                if (!ctx.Scope.IsInsideMaster(dn))
                {
                    issues.Warning("GROUP_OUTSIDE_MASTER_OU", t.T("The group is outside the master OU, Deckside does not change it: {0}", dn));
                    continue;
                }

                var group = groups.FirstOrDefault(g => DistinguishedName.AreEqual(g.Dn, dn));
                if (group is not null && ProtectedObjects.IsProtectedGroup(group, s.ExtraProtectedGroups))
                {
                    issues.Warning("PROTECTED_GROUP_KEPT", t.T("Protected group, it is not removed: {0}", dn));
                    continue;
                }

                if (group is null)
                {
                    issues.Warning("GROUP_NOT_READ", t.T("The group could not be read, it is not removed: {0}", dn));
                    continue;
                }

                if (request.RemoveAllGroups || ctx.Profiles.IsManaged(dn))
                {
                    toRemove.Add(dn);
                }
            }
        }

        return plan with
        {
            SourceOu = user.ParentDn,
            TargetOu = DistinguishedName.Normalize(targetOu),
            NewDn = newDn,
            AccountControlBefore = uacBefore,
            AccountControlAfter = uacAfter,
            DescriptionBefore = descriptionBefore,
            DescriptionAfter = descriptionAfter,
            Changes = changes,
            GroupsBefore = groupsBefore,
            GroupsToRemove = toRemove,
            Disable = o.Disable,
            UnprotectFirst = protectedFromDeletion && o.UnprotectToMove,
            ProtectAfter = o.ProtectAfter || (protectedFromDeletion && o.UnprotectToMove),
            Issues = issues.Items,
        };
    }
}
