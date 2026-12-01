using Deckside.Core.Directory;
using Deckside.Core.Health;
using Deckside.Core.Localization;
using Deckside.Core.Reports;
using Deckside.Core.Settings;
using Deckside.Core.Time;
using Deckside.Directory;

namespace Deckside.Operations;

/// <summary>
/// The domain hygiene report: reads users and computers under the base OU (paged, only the attributes it
/// needs), leaves out the excluded OUs and builds the tables. Read only: it never writes.
/// </summary>
public static class DomainReportOperation
{
    public static DomainReport Run(IDirectory directory, AppSettings settings, IClock clock, Translator t, Action<string>? status, CancellationToken cancellation)
    {
        var scope = ReportScope.From(settings);
        if (!scope.IsConfigured)
        {
            throw new DirectoryException("REPORT_BASE_NOT_CONFIGURED", "");
        }

        status?.Invoke(t.T("Reading users of {0}...", scope.BaseOu));
        var users = directory.Search(scope.BaseOu, LdapFilter.Users, SearchDepth.Subtree, HealthRules.Attributes, cancellation);
        status?.Invoke(t.T("Reading computers of {0}...", scope.BaseOu));
        var computers = directory.Search(scope.BaseOu, LdapFilter.Computers, SearchDepth.Subtree, HealthRules.Attributes, cancellation);

        var since = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
        if (settings.Report.PreciseDisableDate)
        {
            var disabled = users.Where(o => o.IsUser).Concat(computers.Where(o => o.IsComputer))
                .Where(o => o.AccountControl.HasFlag(UserAccountControl.AccountDisable) && !scope.IsExcluded(o.Dn))
                .ToList();
            for (var i = 0; i < disabled.Count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                if (i % 25 == 0)
                {
                    status?.Invoke(t.T("Reading the disable date of {0} of {1} disabled objects...", i + 1, disabled.Count));
                }

                try
                {
                    var meta = directory.Get(disabled[i].Dn, [ReplicationMetadata.Attribute]);
                    var date = meta is null ? null : ReplicationMetadata.LastChange(meta.GetAll(ReplicationMetadata.Attribute), "userAccountControl");
                    if (date is not null)
                    {
                        since[disabled[i].Dn] = date.Value;
                    }
                }
                catch (DirectoryException)
                {
                    // Without rights to the metadata the report falls back to whenChanged for that object.
                }
            }
        }

        var info = directory.Info;
        var server = info.DcHostName.Length > 0 ? info.Server + " (" + info.DcHostName + ")" : info.Server;
        return DomainReportBuilder.Build(users, computers, scope, settings.Report, since, clock, t, server, info.BoundAs);
    }
}
