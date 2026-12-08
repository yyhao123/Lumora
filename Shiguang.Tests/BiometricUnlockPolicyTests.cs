using Shiguang.Core.Platform;

namespace Shiguang.Tests;

/// <summary>
/// The biometric app-lock decision matrix, pinned as pure logic: the
/// flag is inert without a PIN, the settings row hides only on
/// channel-less platforms, the lock episode spends exactly one
/// automatic prompt, and only a system-confirmed success opens the
/// gate. (Availability / outcome values are the Core enums the Android
/// framework implementation maps onto.)
/// </summary>
public sealed class BiometricUnlockPolicyTests
{
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public void IsEffective_RequiresPinAndFlag(bool hasPin, bool storedEnabled, bool expected)
    {
        Assert.Equal(expected, BiometricUnlockPolicy.IsEffective(hasPin, storedEnabled));
    }

    [Theory]
    [InlineData(BiometricAvailability.Available, BiometricSettingPresentation.Toggle)]
    [InlineData(BiometricAvailability.NoHardware, BiometricSettingPresentation.UnavailableHint)]
    [InlineData(BiometricAvailability.NoneEnrolled, BiometricSettingPresentation.UnavailableHint)]
    [InlineData(BiometricAvailability.TemporarilyUnavailable, BiometricSettingPresentation.UnavailableHint)]
    [InlineData(BiometricAvailability.Unsupported, BiometricSettingPresentation.Hidden)]
    public void SettingPresentation_MapsAvailability(BiometricAvailability availability, BiometricSettingPresentation expected)
    {
        Assert.Equal(expected, BiometricUnlockPolicy.SettingPresentation(availability));
    }

    [Fact]
    public void ShouldAutoPrompt_TrueOnlyForTheFullHappyPath()
    {
        Assert.True(BiometricUnlockPolicy.ShouldAutoPrompt(
            hasPin: true, storedEnabled: true, BiometricAvailability.Available, alreadyPromptedThisLockEpisode: false));
    }

    [Theory]
    [InlineData(false, true, BiometricAvailability.Available, false)] // no PIN: flag inert
    [InlineData(true, false, BiometricAvailability.Available, false)] // not opted in
    [InlineData(true, true, BiometricAvailability.NoneEnrolled, false)] // nothing enrolled
    [InlineData(true, true, BiometricAvailability.NoHardware, false)]
    [InlineData(true, true, BiometricAvailability.TemporarilyUnavailable, false)]
    [InlineData(true, true, BiometricAvailability.Unsupported, false)]
    [InlineData(true, true, BiometricAvailability.Available, true)] // episode budget already spent
    public void ShouldAutoPrompt_FalseWhenAnyFactorMissing(
        bool hasPin, bool storedEnabled, BiometricAvailability availability, bool alreadyPrompted)
    {
        Assert.False(BiometricUnlockPolicy.ShouldAutoPrompt(hasPin, storedEnabled, availability, alreadyPrompted));
    }

    [Fact]
    public void CanManualPrompt_HasNoEpisodeBudget()
    {
        // After an automatic prompt was spent and dismissed, the pad's
        // manual button must still be able to re-invoke the prompt:
        // CanManualPrompt takes no episode input at all.
        Assert.True(BiometricUnlockPolicy.CanManualPrompt(true, true, BiometricAvailability.Available));
        Assert.False(BiometricUnlockPolicy.CanManualPrompt(true, false, BiometricAvailability.Available));
        Assert.False(BiometricUnlockPolicy.CanManualPrompt(false, true, BiometricAvailability.Available));
        Assert.False(BiometricUnlockPolicy.CanManualPrompt(true, true, BiometricAvailability.NoneEnrolled));
    }

    [Theory]
    [InlineData(BiometricAuthOutcome.Succeeded, true)]
    [InlineData(BiometricAuthOutcome.Cancelled, false)]
    [InlineData(BiometricAuthOutcome.Failed, false)]
    public void UnlocksApp_OnlyOnSuccess(BiometricAuthOutcome outcome, bool expected)
    {
        Assert.Equal(expected, BiometricUnlockPolicy.UnlocksApp(outcome));
    }
}
