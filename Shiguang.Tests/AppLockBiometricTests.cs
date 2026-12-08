using Shiguang.App.ViewModels;
using Shiguang.Core.Platform;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// App-lock biometric flows at the view-model seam (the Android prompt
/// itself is a device-verification surface; everything the app decides
/// around it is pinned here): enabling requires PIN verification,
/// removing the PIN retires the flag, the lock screen auto-prompts
/// exactly once per episode, and every non-success falls back to the
/// PIN pad without re-prompting.
/// </summary>
public sealed class AppLockBiometricTests
{
    private const string Pin = "1234";

    private static async Task<(AppLockViewModel Vm, FakeSettingsService Settings, FakeBiometricUnlockService Biometric)>
        CreateLockedVmAsync(bool biometricFlag, BiometricAvailability availability = BiometricAvailability.Available)
    {
        var settings = new FakeSettingsService();
        await settings.SetAsync(SettingKeys.AppLockPinHash, AppLockPin.CreateHash(Pin));
        await settings.SetAsync(SettingKeys.AppLockBiometricEnabled, biometricFlag);
        var biometric = new FakeBiometricUnlockService { Availability = availability };
        var vm = new AppLockViewModel(settings, biometric);
        await vm.InitializeAsync();
        return (vm, settings, biometric);
    }

    private static async Task EnterPinAndConfirmAsync(AppLockViewModel vm, string pin)
    {
        foreach (var digit in pin)
        {
            vm.PressDigitCommand.Execute(digit.ToString());
        }

        await vm.ConfirmCommand.ExecuteAsync(null);
    }

    [Fact]
    public async Task EnableBiometric_RequiresPinVerification()
    {
        var (vm, settings, _) = await CreateLockedVmAsync(biometricFlag: false);
        Assert.False(vm.IsBiometricEnabled);
        Assert.True(vm.CanToggleBiometric);

        await vm.ToggleBiometricCommand.ExecuteAsync(null);
        Assert.True(vm.IsPinSheetOpen);
        Assert.False(vm.IsBiometricEnabled);

        // Wrong PIN: no enable, sheet stays open for a retry.
        await EnterPinAndConfirmAsync(vm, "9999");
        Assert.False(vm.IsBiometricEnabled);
        Assert.True(vm.IsPinSheetOpen);

        vm.CancelPadCommand.Execute(null);
        Assert.False(vm.IsPinSheetOpen);

        await vm.ToggleBiometricCommand.ExecuteAsync(null);
        await EnterPinAndConfirmAsync(vm, Pin);
        Assert.True(vm.IsBiometricEnabled);
        Assert.False(vm.IsPinSheetOpen);
        Assert.True(await settings.GetAsync(SettingKeys.AppLockBiometricEnabled, false));
    }

    [Fact]
    public async Task DisableBiometric_IsImmediateWithoutPad()
    {
        var (vm, settings, _) = await CreateLockedVmAsync(biometricFlag: true);
        Assert.True(vm.IsBiometricEnabled);

        await vm.ToggleBiometricCommand.ExecuteAsync(null);

        Assert.False(vm.IsBiometricEnabled);
        Assert.False(vm.IsPinSheetOpen);
        Assert.False(await settings.GetAsync(SettingKeys.AppLockBiometricEnabled, false));
    }

    [Fact]
    public async Task ToggleBiometric_WhenUnavailable_NeverOpensPad()
    {
        var (vm, _, _) = await CreateLockedVmAsync(
            biometricFlag: false, availability: BiometricAvailability.NoneEnrolled);

        Assert.False(vm.CanToggleBiometric);
        Assert.True(vm.ShowBiometricSetting); // the row explains instead of toggling

        await vm.ToggleBiometricCommand.ExecuteAsync(null);
        Assert.False(vm.IsPinSheetOpen);
        Assert.False(vm.IsBiometricEnabled);
    }

    [Fact]
    public async Task DisablePin_ClearsBiometricFlag()
    {
        var (vm, settings, _) = await CreateLockedVmAsync(biometricFlag: true);
        Assert.True(vm.IsBiometricEnabled);

        vm.BeginDisablePinCommand.Execute(null);
        await EnterPinAndConfirmAsync(vm, Pin);

        Assert.False(vm.HasPin);
        Assert.False(vm.IsBiometricEnabled);
        Assert.False(await settings.GetAsync(SettingKeys.AppLockBiometricEnabled, false));
    }

    [Fact]
    public async Task ChangePin_KeepsBiometricEnabled()
    {
        var (vm, _, _) = await CreateLockedVmAsync(biometricFlag: true);

        vm.BeginChangePinCommand.Execute(null);
        await EnterPinAndConfirmAsync(vm, Pin); // verify current
        await EnterPinAndConfirmAsync(vm, "5678"); // set new
        await EnterPinAndConfirmAsync(vm, "5678"); // confirm new

        Assert.True(vm.HasPin);
        Assert.True(vm.IsBiometricEnabled);
    }

    [Fact]
    public async Task LockShown_AutoPromptsOnce_AndSuccessUnlocks()
    {
        var (vm, _, biometric) = await CreateLockedVmAsync(biometricFlag: true);
        Assert.True(vm.IsLocked);
        biometric.Outcomes.Enqueue(BiometricAuthOutcome.Succeeded);

        await vm.OnLockScreenShownAsync();

        Assert.Equal(1, biometric.AuthenticateCallCount);
        Assert.False(vm.IsLocked);
    }

    [Fact]
    public async Task LockShown_Cancelled_StaysLocked_NoAutoReprompt_ManualRetryStillWorks()
    {
        var (vm, _, biometric) = await CreateLockedVmAsync(biometricFlag: true);
        biometric.Outcomes.Enqueue(BiometricAuthOutcome.Cancelled);

        await vm.OnLockScreenShownAsync();
        Assert.True(vm.IsLocked);
        Assert.Equal(1, biometric.AuthenticateCallCount);

        // The episode's automatic budget is spent: re-showing the lock
        // screen must not prompt again on its own.
        await vm.OnLockScreenShownAsync();
        Assert.Equal(1, biometric.AuthenticateCallCount);
        Assert.True(vm.IsLocked);

        // …but the pad's manual button re-invokes it, and a success
        // there unlocks exactly like a PIN success.
        Assert.True(vm.ShowBiometricUnlock);
        biometric.Outcomes.Enqueue(BiometricAuthOutcome.Succeeded);
        await vm.PromptBiometricCommand.ExecuteAsync(null);
        Assert.Equal(2, biometric.AuthenticateCallCount);
        Assert.False(vm.IsLocked);
    }

    [Fact]
    public async Task LockShown_FailedOutcome_StaysLockedOnPinPad()
    {
        var (vm, _, biometric) = await CreateLockedVmAsync(biometricFlag: true);
        biometric.Outcomes.Enqueue(BiometricAuthOutcome.Failed);

        await vm.OnLockScreenShownAsync();

        Assert.True(vm.IsLocked);
        Assert.Equal(1, biometric.AuthenticateCallCount);
        Assert.True(vm.ShowBiometricUnlock); // manual retry remains offered
    }

    [Fact]
    public async Task LockShown_WhenBiometricUnavailable_NeverPrompts()
    {
        var (vm, _, biometric) = await CreateLockedVmAsync(
            biometricFlag: true, availability: BiometricAvailability.NoHardware);
        Assert.True(vm.IsLocked);

        await vm.OnLockScreenShownAsync();

        Assert.Equal(0, biometric.AuthenticateCallCount);
        Assert.True(vm.IsLocked);
        Assert.False(vm.ShowBiometricUnlock);
    }

    [Fact]
    public async Task BiometricFlagWithoutPin_IsInert()
    {
        var settings = new FakeSettingsService();
        await settings.SetAsync(SettingKeys.AppLockBiometricEnabled, true);
        var vm = new AppLockViewModel(settings, new FakeBiometricUnlockService());
        await vm.InitializeAsync();

        Assert.False(vm.HasPin);
        Assert.False(vm.IsLocked);
        Assert.False(vm.IsBiometricEnabled);
        Assert.False(vm.ShowBiometricSetting);
    }
}
