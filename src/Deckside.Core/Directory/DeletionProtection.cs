namespace Deckside.Core.Directory;

/// <summary>
/// "Protect object from accidental deletion", as the console and <c>Set-ADObject -ProtectedFromAccidentalDeletion</c>
/// do it: an explicit ACE that denies Everyone (S-1-1-0) DELETE and DELETE_TREE on the object. This class only
/// adds or removes that ACE in a self-relative security descriptor; it never touches any other ACE.
/// The result holds only the DACL and must be written with the SD flags control set to DACL.
/// (The console also denies "delete child" on the parent OU; that ACE is not needed to move or protect the
/// object and is left as it is.)
/// </summary>
public static class DeletionProtection
{
    public const uint Delete = 0x00010000;
    public const uint DeleteTree = 0x00000040;
    public const uint Mask = Delete | DeleteTree;

    private const byte AccessDeniedAceType = 0x01;
    private const byte InheritedAce = 0x10;
    private const ushort SelfRelative = 0x8000;
    private const ushort DaclPresent = 0x0004;
    private const ushort DaclKeep = 0x0100 | 0x0400 | 0x1000; // auto-inherit req, auto-inherited, protected

    /// <summary>S-1-1-0 (Everyone) in binary form.</summary>
    private static readonly byte[] Everyone = [1, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0];

    public static bool IsProtected(byte[] descriptor) =>
        ReadAces(descriptor, out _, out _).Any(a => IsProtectionAce(a) && (a.Mask & Mask) == Mask);

    /// <summary>
    /// The new descriptor (DACL only) with the protection added or removed, or null when nothing has to change.
    /// </summary>
    public static byte[]? Apply(byte[] descriptor, bool protect)
    {
        var aces = ReadAces(descriptor, out var control, out var aclRevision);
        if (protect)
        {
            if (aces.Any(a => IsProtectionAce(a) && (a.Mask & Mask) == Mask))
            {
                return null;
            }

            // Explicit deny ACEs go first (canonical order).
            aces.Insert(0, new Ace(AccessDeniedAceType, 0, Mask, [.. Everyone], []));
        }
        else
        {
            var changed = false;
            for (var i = aces.Count - 1; i >= 0; i--)
            {
                var a = aces[i];
                if (!IsProtectionAce(a) || (a.Mask & Mask) == 0)
                {
                    continue;
                }

                changed = true;
                var rest = a.Mask & ~Mask;
                if (rest == 0)
                {
                    aces.RemoveAt(i);
                }
                else
                {
                    aces[i] = a with { Mask = rest };
                }
            }

            if (!changed)
            {
                return null;
            }
        }

        return Write(aces, control, aclRevision);
    }

    private static bool IsProtectionAce(Ace a) =>
        a.Type == AccessDeniedAceType && (a.Flags & InheritedAce) == 0 && a.Sid.AsSpan().SequenceEqual(Everyone);

    private sealed record Ace(byte Type, byte Flags, uint Mask, byte[] Sid, byte[] Raw);

    private static List<Ace> ReadAces(byte[] sd, out ushort control, out byte aclRevision)
    {
        if (sd.Length < 20 || sd[0] != 1)
        {
            throw new FormatException("Not a self-relative security descriptor.");
        }

        control = BitConverter.ToUInt16(sd, 2);
        var daclOffset = (int)BitConverter.ToUInt32(sd, 16);
        var aces = new List<Ace>();
        aclRevision = 4;
        if ((control & DaclPresent) == 0 || daclOffset == 0)
        {
            return aces;
        }

        if (daclOffset + 8 > sd.Length)
        {
            throw new FormatException("Invalid DACL offset.");
        }

        aclRevision = sd[daclOffset];
        var count = BitConverter.ToUInt16(sd, daclOffset + 4);
        var p = daclOffset + 8;
        for (var i = 0; i < count; i++)
        {
            if (p + 4 > sd.Length)
            {
                throw new FormatException("Truncated ACE.");
            }

            var type = sd[p];
            var flags = sd[p + 1];
            var size = BitConverter.ToUInt16(sd, p + 2);
            if (size < 8 || p + size > sd.Length)
            {
                throw new FormatException("Invalid ACE size.");
            }

            var raw = sd[p..(p + size)];
            var mask = BitConverter.ToUInt32(sd, p + 4);
            // Only plain (non-object) ACEs carry the SID right after the mask; object ACEs keep their raw bytes.
            var sid = type is 0x00 or 0x01 ? sd[(p + 8)..(p + size)] : [];
            aces.Add(new Ace(type, flags, mask, sid, raw));
            p += size;
        }

        return aces;
    }

    private static byte[] Write(List<Ace> aces, ushort control, byte aclRevision)
    {
        var body = new List<byte>();
        foreach (var a in aces)
        {
            byte[] bytes;
            if (a.Raw.Length > 0)
            {
                bytes = [.. a.Raw];
                BitConverter.GetBytes(a.Mask).CopyTo(bytes, 4); // the mask may have been reduced
            }
            else
            {
                var size = (ushort)(8 + a.Sid.Length);
                bytes = new byte[size];
                bytes[0] = a.Type;
                bytes[1] = a.Flags;
                BitConverter.GetBytes(size).CopyTo(bytes, 2);
                BitConverter.GetBytes(a.Mask).CopyTo(bytes, 4);
                a.Sid.CopyTo(bytes, 8);
            }

            body.AddRange(bytes);
        }

        var aclSize = (ushort)(8 + body.Count);
        var result = new byte[20 + aclSize];
        result[0] = 1;
        BitConverter.GetBytes((ushort)(SelfRelative | DaclPresent | (control & DaclKeep))).CopyTo(result, 2);
        BitConverter.GetBytes(20u).CopyTo(result, 16); // owner, group and SACL offsets stay 0: only the DACL is sent
        result[20] = aclRevision;
        BitConverter.GetBytes(aclSize).CopyTo(result, 22);
        BitConverter.GetBytes((ushort)aces.Count).CopyTo(result, 24);
        body.CopyTo(result, 28);
        return result;
    }
}
