using Ezvpn.Core;
using Xunit;

namespace Ezvpn.Core.Tests;

public class ServerKeyFingerprintTests
{
    private const string Valid = TestKeys.Fingerprint;

    [Fact]
    public void AcceptsACanonicalFingerprint()
    {
        Assert.True(ServerKeyFingerprint.IsValid(Valid));
        Assert.True(ServerKeyFingerprint.IsValid("SHA384:" + string.Concat(Enumerable.Repeat("aB3-_x9Z", 8))));
    }

    [Fact]
    public void TrimsSurroundingWhitespaceLikeTheCore()
    {
        Assert.True(ServerKeyFingerprint.IsValid($"  {Valid}\n"));
    }

    [Fact]
    public void RejectsAWrongOrMissingPrefix()
    {
        var encoded = Valid["SHA384:".Length..];
        Assert.False(ServerKeyFingerprint.IsValid(null));
        Assert.False(ServerKeyFingerprint.IsValid(""));
        Assert.False(ServerKeyFingerprint.IsValid(encoded));
        Assert.False(ServerKeyFingerprint.IsValid("sha384:" + encoded));
        Assert.False(ServerKeyFingerprint.IsValid("SHA256:" + encoded));
    }

    [Fact]
    public void RejectsAWrongLength()
    {
        Assert.False(ServerKeyFingerprint.IsValid(Valid[..^1]));
        Assert.False(ServerKeyFingerprint.IsValid(Valid + "A"));
    }

    [Theory]
    [InlineData("+")]
    [InlineData("/")]
    [InlineData("=")]
    [InlineData(" ")]
    [InlineData("é")]
    public void RejectsCharactersOutsideBase64Url(string bad)
    {
        Assert.False(ServerKeyFingerprint.IsValid(Valid[..^1] + bad));
    }
}
