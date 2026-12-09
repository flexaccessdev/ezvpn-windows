namespace Ezvpn.Core;

/// <summary>
/// Why the core refused a secret key (<c>mldsa87-sec:…</c>). A secret key ends
/// in a checksum, so the core tells one that was mistyped from something that
/// is not a secret key at all.
/// </summary>
public enum SecretKeyRefusal
{
    /// <summary>It has a secret key's shape and its checksum does not match.</summary>
    Mistyped,

    /// <summary>It is not a secret key: another prefix, characters or length.</summary>
    Malformed,
}

/// <summary>
/// What the core makes of a secret key — normally from
/// <c>AuthKey.Check</c>, which reads it off <c>ezvpn_client_public_key_id</c>'s
/// return value.
/// </summary>
public abstract record SecretKeyCheck
{
    private SecretKeyCheck()
    {
    }

    /// <summary>It is a key, with this public key ID (<c>mldsa87-id:…</c>).</summary>
    public sealed record Valid(string PublicKeyId) : SecretKeyCheck;

    /// <summary>It is not a key.</summary>
    public sealed record Refused(SecretKeyRefusal Why) : SecretKeyCheck
    {
        /// <summary>What to do about it, repeating nothing of the key.</summary>
        public string Message => Why switch
        {
            SecretKeyRefusal.Mistyped =>
                "The secret key's checksum does not match: check it for a mistyped character.",
            _ => "Not a valid secret key (expected mldsa87-sec: and 48 more characters).",
        };
    }

    /// <summary>
    /// The check itself failed (the key library on a well-formed key), which
    /// says nothing about the key: a stored one must not be taken for
    /// something that is no key. <see cref="Reason"/> is the failure alone,
    /// with no full stop: whoever shows it says what could not be done.
    /// </summary>
    public sealed record Failed(string Reason) : SecretKeyCheck;
}
