using System.Globalization;
using Deckside.Core.Directory;
using Deckside.Core.Localization;
using Deckside.Core.Naming;
using Deckside.Core.Plans;
using Deckside.Core.Procedures;
using Deckside.Core.Profiles;
using Deckside.Core.Security;
using Deckside.Core.Settings;
using Deckside.Core.Text;
using Deckside.Core.Time;
using Deckside.Directory;

namespace Deckside.Operations;

/// <summary>"Users: create" with the procedure of the settings: plan (read only), then execute after confirmation.</summary>
public static class UserCreationOperation
{
    public static UserCreationPlan Plan(IDirectory directory, AppSettings settings, ProfileCatalog profiles, UserCreationRequest request, IClock clock, Translator t)
    {
        var p = settings.UserCreation;
        var pattern = p.AccountPatterns.FirstOrDefault(a => string.Equals(a.Label, request.AccountPattern, StringComparison.OrdinalIgnoreCase)) ?? p.AccountPatterns.FirstOrDefault();
        IReadOnlyList<ExistingName> existing = [];
        if (pattern is not null && request.ManualAccount.Trim().Length == 0 && SequencePattern.TryParse(pattern.Pattern, out var sp))
        {
            existing = [.. directory.Search(directory.Info.DefaultNamingContext, LdapFilter.StartsWith("sAMAccountName", sp!.Prefix), SearchDepth.Subtree, ["sAMAccountName"])
                .Where(o => o.SamAccountName is not null)
                .Select(o => new ExistingName(o.SamAccountName!, o.Dn))];
        }

        var ctx = Context(directory, settings, profiles, clock, t);
        return UserCreationProcedure.Plan(p, request, existing, ctx);
    }

    public static OperationResult Execute(IDirectory directory, AppSettings settings, UserCreationPlan plan, string password, IClock clock, Translator t, string evidenceRoot, Action<string>? live = null)
    {
        if (!plan.CanExecute)
        {
            throw new InvalidOperationException("The plan has errors.");
        }

        var masker = new SecretMasker();
        masker.Register(password);
        var evidence = new Evidence(Path.Combine(evidenceRoot, DataPaths.EvidenceFolderName(EvidenceKind.User, plan.SamAccountName, clock)), masker, live);
        evidence.Write("plan.txt", PlanText.Render(plan, t));
        var status = "FAILED";
        try
        {
            // Rule 7: everything that must be unique is checked again right before writing.
            var checker = new DirectoryUniquenessChecker(directory);
            foreach (var (attribute, value) in plan.UniqueValues)
            {
                var taken = attribute.ToLowerInvariant() switch
                {
                    "samaccountname" => checker.IsSamAccountNameTaken(value),
                    "cn" => checker.IsCnTaken(value),
                    "mail" => checker.IsMailTaken(value),
                    "userprincipalname" => checker.IsUpnTaken(value),
                    _ => checker.IsValueTaken(attribute, value),
                };
                if (taken)
                {
                    evidence.Log("ERROR", t.T("{0} '{1}' was taken by another object after the preview. Nothing was created; preview again.", attribute, value));
                    return Finish("FAILED");
                }
            }

            if (checker.IsDnTaken(plan.Dn))
            {
                evidence.Log("ERROR", t.T("An object already exists with the DN {0}", plan.Dn));
                return Finish("FAILED");
            }

            directory.Add(plan.Dn, plan.Attributes);
            evidence.Log("OK", t.T("Account created disabled: {0}", plan.Dn));
            status = "PARTIAL";

            directory.SetPassword(plan.Dn, password);
            evidence.Log("OK", t.T("Initial password set."));
            if (plan.MustChangePassword)
            {
                directory.Modify(plan.Dn, [AttributeModification.Replace("pwdLastSet", "0")]);
                evidence.Log("OK", t.T("The user must change the password at next logon."));
            }

            directory.Modify(plan.Dn, [AttributeModification.Replace("userAccountControl", AccountControlValues.UserEnabled.ToString(CultureInfo.InvariantCulture))]);
            evidence.Log("OK", t.T("Account enabled."));

            var warnings = 0;
            if (plan.ProtectFromDeletion)
            {
                try
                {
                    directory.SetProtectedFromDeletion(plan.Dn, true);
                    evidence.Log("OK", t.T("Protected from accidental deletion."));
                }
                catch (DirectoryException ex)
                {
                    warnings++;
                    evidence.Log("WARN", t.T("Could not protect it from accidental deletion: {0}", ex.Message));
                }
            }

            foreach (var group in plan.GroupsToAdd)
            {
                try
                {
                    directory.AddMember(group, plan.Dn);
                    evidence.Log("OK", t.T("Added to {0}", group));
                }
                catch (DirectoryException ex)
                {
                    warnings++;
                    evidence.Log("WARN", t.T("Could not add it to {0}: {1}", group, ex.Message));
                }
            }

            var check = directory.Get(plan.Dn, ["sAMAccountName", "userAccountControl"]);
            if (check is null || !string.Equals(check.SamAccountName, plan.SamAccountName, StringComparison.OrdinalIgnoreCase))
            {
                evidence.Log("ERROR", t.T("The account could not be read back after creating it."));
                return Finish("PARTIAL");
            }

            return Finish(warnings == 0 ? "CREATED" : "PARTIAL");
        }
        catch (DirectoryException ex)
        {
            evidence.Log("ERROR", status == "PARTIAL"
                ? t.T("Stopped: {0}. The account exists but stays disabled; fix it and enable it by hand.", ex.Message)
                : t.T("Nothing was created: {0}", ex.Message));
            return Finish(status);
        }

        OperationResult Finish(string final)
        {
            evidence.Log(final == "CREATED" ? "OK" : "WARN", "RESULT " + final);
            evidence.Close();
            return new OperationResult(final, plan.Dn, evidence.Lines, evidence.Folder);
        }
    }

    internal static PlanningContext Context(IDirectory directory, AppSettings settings, ProfileCatalog profiles, IClock clock, Translator t) =>
        new(settings, t, new DirectoryUniquenessChecker(directory), profiles,
            dn => directory.Get(dn, ["objectClass", "objectSid", "adminCount", "sAMAccountName", "cn"]), clock);
}
