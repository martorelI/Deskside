namespace Deckside.Core.Directory;

/// <summary>Attributes Deckside never writes, whatever a procedure of the settings says.</summary>
public static class WriteRules
{
    /// <summary>Security-sensitive attributes: never written by any operation or procedure.</summary>
    public static readonly IReadOnlyList<string> ForbiddenAttributes =
    [
        "nTSecurityDescriptor", "member", "memberOf", "adminCount", "sIDHistory", "objectSid", "servicePrincipalName",
        "msDS-AllowedToDelegateTo", "msDS-AllowedToActOnBehalfOfOtherIdentity", "msDS-KeyCredentialLink",
        "altSecurityIdentities", "primaryGroupID", "scriptPath", "profilePath", "homeDirectory", "unicodePwd", "userPassword",
        "gPLink", "gPOptions", "msDS-SupportedEncryptionTypes", "userCertificate", "msDS-GroupMSAMembership",
    ];

    /// <summary>Set by Deckside itself in a create or offboarding; a procedure cannot set them directly.</summary>
    public static readonly IReadOnlyList<string> ReservedAttributes =
    [
        "objectClass", "cn", "name", "distinguishedName", "sAMAccountName", "userAccountControl", "pwdLastSet", "objectGUID",
        "lockoutTime", "accountExpires",
    ];

    public static bool IsForbidden(string attribute) => ForbiddenAttributes.Contains(attribute, StringComparer.OrdinalIgnoreCase);

    public static bool IsReserved(string attribute) => ReservedAttributes.Contains(attribute, StringComparer.OrdinalIgnoreCase);

    /// <summary>LDAP attribute name: a letter, then letters, digits or hyphens.</summary>
    public static bool IsValidName(string? attribute) =>
        !string.IsNullOrEmpty(attribute) && char.IsAsciiLetter(attribute[0]) && attribute.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && attribute.Length <= 64;
}
