# Procedures (new user, offboarding)

Nothing company-specific lives in the code. Each company describes its procedures in `Settings/settings.json`
(sections `UserCreation` and `Offboarding`), editable in **Settings → Procedures** with a "Validate" button.
A procedure with problems is kept (so it can be fixed) but never runs.

## Expressions

Every attribute value is an expression, in the spirit of a PowerShell one-liner:

```
upper(trim(surname)) + " " + proper(trim(given))
proper(nospaces(noaccents($givenName))) + "." + proper(nospaces(noaccents($sn))) + "@example.com"
```

- `"text"` or `'text'` (a doubled quote is a literal quote); `+` joins; parentheses group.
- `given` is a **form field** (its `Key`); `$name` is a **value computed above** (an earlier attribute such as
  `$mail`, or a built-in: `$sam`, `$domain`, `$upnSuffix`, `$ticket`). In fallbacks `$n` counts 2, 3... 99.
- Offboarding: `ticket`, `reason`, `operator` are the typed data and `attr("title")` is the current value.
- Functions: `upper lower proper trim noaccents nospaces alnum first initial left right pad replace match
  ifempty ifnotempty join attr date` (help in Settings). `date("MMM d, yyyy", "+1M", "en-US")` = today plus an
  offset (`d w M y h`) in a culture. Regular expressions have a time limit.

## New user (`UserCreation`)

| Key | Meaning |
|---|---|
| `Fields` | Form fields: `Key`, `Label`, `Required`, `Pattern` (regex) + `PatternMessage`, `Choices` (fixed list), `UniqueAttribute` (value must be free in the whole domain, e.g. `employeeNumber`), `Default`. |
| `AccountPatterns` | Sequential account names to choose from: `Label`, `Pattern` (`ABC81{seq:3}`), `FirstNumber`. The next number is searched in the whole domain; the operator can type another name. |
| `Attributes` | In order: `Name` (LDAP attribute, also custom ones such as `extensionAttribute1`), `Value` (expression; empty result = not written), `Unique` (`None`, `Warn`, `Error`: namesake check in the whole domain), `Fallbacks` (tried when taken). |
| `Cn` | Name of the object in its OU (same shape as an attribute; unique in the domain). |
| `TypedPassword`, `MustChangePassword`, `ProtectFromDeletion`, `TargetOU`, `Culture` | As named. |

Security attributes (ACLs, SPNs, delegation, SID history, `member`...) and those Deckside sets itself
(`sAMAccountName`, `userAccountControl`, `pwdLastSet`, `cn`...) are refused in a procedure.

## Offboarding (`Offboarding`)

| Key | Meaning |
|---|---|
| `SearchBase` / `TargetOU` | Where the account is looked for / moved (empty = users OU / disabled OU; both inside the master OU). |
| `Changes` | In order: `Name`, `Action` (`Set` with a `Value` expression, or `Clear`). E.g. a title that keeps the employee number, an `extensionAttribute`, `msExchHideFromAddressLists` = `"TRUE"`, clear `manager`. |
| `GroupRemoval` | Proposed to the operator (`None`, `Managed`, `All`); protected groups and groups outside the master OU are never removed. |
| `Disable`, `UnprotectToMove`, `ProtectAfter` | Disable; remove "protect from accidental deletion" to move it and put it back; protect after the move. |
| `DescriptionPattern` | Simple pattern kept from the first version (`{date} {ticket} {reason} {operator} {previous}`); empty = not changed. |

Before changing anything the offboarding writes `before.json` (every attribute read and the groups) in its
record folder, so it can be reverted by hand. Each change is applied on its own: one that fails (e.g. an
Exchange attribute not in the schema) is logged and the rest continue.
