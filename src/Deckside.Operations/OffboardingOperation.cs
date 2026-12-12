using System.Globalization;
using Deckside.Core.Directory;
using Deckside.Core.Localization;
using Deckside.Core.Plans;
using Deckside.Core.Profiles;
using Deckside.Core.Security;
using Deckside.Core.Settings;
using Deckside.Core.Text;
using Deckside.Core.Time;
using Deckside.Directory;

namespace Deckside.Operations;

/// <summary>Offboarding with the procedure of the settings: find the account, plan (read only), execute after confirmation.</summary>
public static class OffboardingOperation
{
    /// <summary>Looks for the account by sAMAccountName under the offboarding search base (or the users OU).</summary>
    public static DirectoryObject? Find(IDirectory directory, AppSettings settings, string samAccountName)
    {
        var baseDn = settings.Offboarding.SearchBase.Length > 0 ? settings.Offboarding.SearchBase : settings.UsersOU;
        if (!DistinguishedName.IsValid(baseDn) || samAccountName.Trim().Length == 0)
        {
            return null;
        }

        var found = directory.Search(baseDn, LdapFilter.And(LdapFilter.Users, LdapFilter.Equal("sAMAccountName", samAccountName.Trim())), SearchDepth.Subtree,
            OffboardingPlanner.AttributesToRead(settings.Offboarding));
        return found.Count == 1 ? found[0] : null;
    }

    public static OffboardingPlan Plan(IDirectory directory, AppSettings settings, ProfileCatalog profiles, DirectoryObject user, OffboardingRequest request, IClock clock, Translator t)
    {
        var groups = user.GetAll("memberOf")
            .Select(dn => directory.Get(dn, ["objectClass", "objectSid", "adminCount", "sAMAccountName"]))
            .Where(g => g is not null).Select(g => g!).ToList();
        var isProtected = directory.IsProtectedFromDeletion(user.Dn);
        return OffboardingPlanner.Plan(user, groups, request, UserCreationOperation.Context(directory, settings, profiles, clock, t), isProtected);
    }

    public static OperationResult Execute(IDirectory directory, AppSettings settings, OffboardingPlan plan, IClock clock, Translator t, string evidenceRoot, Action<string>? live = null)
    {
        if (!plan.CanExecute)
        {
            throw new InvalidOperationException("The plan has errors.");
        }

        var evidence = new Evidence(Path.Combine(evidenceRoot, DataPaths.EvidenceFolderName(EvidenceKind.Offboarding, plan.SamAccountName + "_" + plan.Request.Ticket, clock)), new SecretMasker(), live);
        evidence.Write("plan.txt", PlanText.Render(plan, t));

        // The previous state first (the group backup of the original procedure): enough to revert by hand.
        var current = directory.Get(plan.SourceDn, OffboardingPlanner.AttributesToRead(settings.Offboarding));
        if (current is null)
        {
            evidence.Log("ERROR", t.T("The account is no longer at {0}. Nothing was changed; search it again.", plan.SourceDn));
            return Finish("FAILED", plan.SourceDn);
        }

        evidence.WriteJson("before.json", new
        {
            plan.SourceDn,
            plan.SamAccountName,
            plan.Request.Ticket,
            plan.Request.Reason,
            plan.Request.Operator,
            Attributes = current.Attributes.ToDictionary(a => a.Key, a => a.Value),
            Groups = plan.GroupsBefore,
        });

        if (ProtectedObjects.IsProtectedAccount(current))
        {
            evidence.Log("ERROR", t.T("Protected account (adminCount or built-in), Deckside never changes it: {0}", plan.SourceDn));
            return Finish("FAILED", plan.SourceDn);
        }

        var warnings = 0;
        var unprotected = false;
        try
        {
            if (plan.UnprotectFirst)
            {
                directory.SetProtectedFromDeletion(plan.SourceDn, false);
                unprotected = true;
                evidence.Log("OK", t.T("Protection from accidental deletion removed (to move it)."));
            }

            void Try(string okText, Action action)
            {
                try
                {
                    action();
                    evidence.Log("OK", okText);
                }
                catch (DirectoryException ex)
                {
                    warnings++;
                    evidence.Log("WARN", okText + " — " + t.T("failed: {0}", ex.Message));
                }
            }

            foreach (var change in plan.Changes)
            {
                Try(change.After.Count == 0 ? t.T("{0} cleared.", change.Name) : t.T("{0} = {1}", change.Name, string.Join("; ", change.After)),
                    () => directory.Modify(plan.SourceDn, [change.After.Count == 0
                        ? new AttributeModification(change.Name, ModificationKind.Delete, [])
                        : new AttributeModification(change.Name, ModificationKind.Replace, change.After)]));
            }

            if (!string.Equals(plan.DescriptionBefore, plan.DescriptionAfter, StringComparison.Ordinal))
            {
                Try(t.T("{0} = {1}", "description", plan.DescriptionAfter),
                    () => directory.Modify(plan.SourceDn, [AttributeModification.Replace("description", plan.DescriptionAfter)]));
            }

            foreach (var group in plan.GroupsToRemove)
            {
                Try(t.T("Removed from {0}", group), () => directory.RemoveMember(group, plan.SourceDn));
            }

            if (plan.Disable && plan.AccountControlBefore != plan.AccountControlAfter)
            {
                directory.Modify(plan.SourceDn, [AttributeModification.Replace("userAccountControl", plan.AccountControlAfter.ToString(CultureInfo.InvariantCulture))]);
                evidence.Log("OK", t.T("Account disabled."));
            }

            directory.Move(plan.SourceDn, plan.TargetOu);
            evidence.Log("OK", t.T("Moved to {0}", plan.TargetOu));
        }
        catch (DirectoryException ex)
        {
            evidence.Log("ERROR", t.T("Stopped: {0}", ex.Message));
            if (unprotected)
            {
                // The move failed: put the protection back where the account still is.
                try
                {
                    directory.SetProtectedFromDeletion(plan.SourceDn, true);
                    evidence.Log("OK", t.T("Protection from accidental deletion restored."));
                }
                catch (DirectoryException again)
                {
                    evidence.Log("ERROR", t.T("The protection could not be restored, check it by hand: {0}", again.Message));
                }
            }

            return Finish("PARTIAL", plan.SourceDn);
        }

        if (plan.ProtectAfter)
        {
            try
            {
                directory.SetProtectedFromDeletion(plan.NewDn, true);
                evidence.Log("OK", t.T("Protected from accidental deletion."));
            }
            catch (DirectoryException ex)
            {
                warnings++;
                evidence.Log("WARN", t.T("Could not protect it from accidental deletion: {0}", ex.Message));
            }
        }

        return Finish(warnings == 0 ? "OFFBOARDED" : "PARTIAL", plan.NewDn);

        OperationResult Finish(string final, string dn)
        {
            evidence.Log(final == "OFFBOARDED" ? "OK" : "WARN", "RESULT " + final);
            evidence.Close();
            return new OperationResult(final, dn, evidence.Lines, evidence.Folder);
        }
    }
}
