using Deckside.Core.Directory;
using Deckside.Core.Plans;
using Deckside.Directory;

namespace Deckside.Operations;

/// <summary>Security rule 7 against the real directory: every check searches the whole domain (default naming context).</summary>
public sealed class DirectoryUniquenessChecker(IDirectory directory) : IUniquenessChecker
{
    private string Domain => directory.Info.DefaultNamingContext;

    public bool IsSamAccountNameTaken(string samAccountName) => Any(LdapFilter.Equal("sAMAccountName", samAccountName));

    public bool IsUpnTaken(string userPrincipalName) => Any(LdapFilter.Equal("userPrincipalName", userPrincipalName));

    public bool IsMailTaken(string address) =>
        Any(LdapFilter.Or(LdapFilter.Equal("mail", address), LdapFilter.Equal("proxyAddresses", "smtp:" + address)));

    public bool IsCnTaken(string cn) => Any(LdapFilter.Equal("cn", cn));

    public bool IsDnTaken(string dn) => DistinguishedName.IsValid(dn) && directory.Get(dn, ["cn"]) is not null;

    public bool IsDnsHostNameTaken(string dnsHostName) => Any(LdapFilter.Equal("dNSHostName", dnsHostName));

    public bool IsValueTaken(string attribute, string value) =>
        WriteRules.IsValidName(attribute) && Any(LdapFilter.Equal(attribute, value));

    private bool Any(string filter) => directory.Search(Domain, filter, SearchDepth.Subtree, ["cn"]).Count > 0;
}
