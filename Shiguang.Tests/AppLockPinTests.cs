using Shiguang.Core.Services;

namespace Shiguang.Tests;

public sealed class AppLockPinTests
{
    [Fact]
    public void CreateHash_ThenVerify_SucceedsForSamePin()
    {
        var stored = AppLockPin.CreateHash("246810");

        Assert.True(AppLockPin.Verify("246810", stored));
    }

    [Fact]
    public void Verify_FailsForWrongPin()
    {
        var stored = AppLockPin.CreateHash("1234");

        Assert.False(AppLockPin.Verify("1235", stored));
        Assert.False(AppLockPin.Verify("12345", stored));
        Assert.False(AppLockPin.Verify(string.Empty, stored));
        Assert.False(AppLockPin.Verify(null, stored));
    }

    [Fact]
    public void CreateHash_UsesRandomSalt_SamePinProducesDifferentRecords()
    {
        var first = AppLockPin.CreateHash("9876");
        var second = AppLockPin.CreateHash("9876");

        Assert.NotEqual(first, second);
        Assert.True(AppLockPin.Verify("9876", first));
        Assert.True(AppLockPin.Verify("9876", second));
    }

    [Fact]
    public void Verify_FailsForMalformedOrTamperedRecords()
    {
        Assert.False(AppLockPin.Verify("1234", null));
        Assert.False(AppLockPin.Verify("1234", string.Empty));
        Assert.False(AppLockPin.Verify("1234", "not-a-hash"));
        Assert.False(AppLockPin.Verify("1234", "v2:100000:AAAA:BBBB"));

        var stored = AppLockPin.CreateHash("1234");
        var parts = stored.Split(':');
        var tamperedHash = (parts[3][0] == 'A' ? 'B' : 'A') + parts[3][1..];
        Assert.False(AppLockPin.Verify("1234", string.Join(':', parts[0], parts[1], parts[2], tamperedHash)));
    }

    [Theory]
    [InlineData("1234", true)]
    [InlineData("123456", true)]
    [InlineData("123", false)]
    [InlineData("1234567", false)]
    [InlineData("12a4", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsValidFormat_EnforcesFourToSixDigits(string? pin, bool expected)
    {
        Assert.Equal(expected, AppLockPin.IsValidFormat(pin));
    }
}
