using System.Runtime.InteropServices;
using System.Text;

namespace Shiguang.Infrastructure.Platform;

/// <summary>
/// Minimal macOS Keychain Services interop (generic-password items)
/// via P/Invoke into Security.framework + CoreFoundation — the macOS
/// counterpart of Android Keystore / Windows DPAPI for custody.
/// Items live in the user's login keychain under one service name
/// with a per-domain account, so diary remembered-unlock and WebDAV
/// credentials stay independent (clearing one never touches the
/// other). Legacy (non-data-protection) keychain is used on purpose:
/// the data-protection keychain requires a keychain-access-groups
/// entitlement this app does not carry, and would fail with
/// errSecMissingEntitlement. The login keychain's ACL binds each
/// item to the creating app identity; another app (or a re-signed
/// build) gets a user prompt or a refusal, never silent access.
///
/// Only result codes cross this boundary — secret bytes are copied
/// out and the CFData released immediately. Callers classify every
/// non-success as transient (H1 pattern); nothing here logs.
/// </summary>
internal static class MacKeychainStore
{
    public const string ServiceName = "Shiguang";

    private const int ErrSecSuccess = 0;
    private const int ErrSecItemNotFound = -25300;

    private const string SecurityFramework =
        "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundationFramework =
        "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private static readonly Lazy<Native> NativeLazy = new(() => new Native());

    /// <summary>Creates or replaces the item. Returns the OSStatus.</summary>
    public static int Set(string account, ReadOnlySpan<byte> secret)
    {
        var native = NativeLazy.Value;
        using var query = BuildQuery(native, account);
        using var value = new CfData(native, secret);
        using var update = CfDictionary.Create(native, (native.KSecValueData, value.Handle));

        var status = native.SecItemUpdate(query.Handle, update.Handle);
        if (status == ErrSecItemNotFound)
        {
            using var add = CfDictionary.Create(
                native,
                (native.KSecClass, native.KSecClassGenericPassword),
                (native.KSecAttrService, query.Service),
                (native.KSecAttrAccount, query.Account),
                (native.KSecValueData, value.Handle));
            status = native.SecItemAdd(add.Handle, IntPtr.Zero);
        }

        return status;
    }

    /// <summary>Reads the item; <c>Secret</c> is non-null only on success.</summary>
    public static (int Status, byte[]? Secret) Get(string account)
    {
        var native = NativeLazy.Value;
        using var query = BuildQuery(native, account);
        using var full = CfDictionary.Create(
            native,
            (native.KSecClass, native.KSecClassGenericPassword),
            (native.KSecAttrService, query.Service),
            (native.KSecAttrAccount, query.Account),
            (native.KSecReturnData, native.KCfBooleanTrue),
            (native.KSecMatchLimit, native.KSecMatchLimitOne));

        var status = native.SecItemCopyMatching(full.Handle, out var result);
        if (status != ErrSecSuccess || result == IntPtr.Zero)
        {
            if (result != IntPtr.Zero)
            {
                native.CFRelease(result);
            }

            return (status == ErrSecSuccess ? -1 : status, null);
        }

        try
        {
            var length = native.CFDataGetLength(result).ToInt64();
            if (length < 0 || length > 64 * 1024)
            {
                return (-2, null);
            }

            var secret = new byte[length];
            if (length > 0)
            {
                Marshal.Copy(native.CFDataGetBytePtr(result), secret, 0, (int)length);
            }

            return (ErrSecSuccess, secret);
        }
        finally
        {
            native.CFRelease(result);
        }
    }

    /// <summary>Deletes the item; missing is success. Returns the OSStatus.</summary>
    public static int Delete(string account)
    {
        var native = NativeLazy.Value;
        using var query = BuildQuery(native, account);
        var status = native.SecItemDelete(query.Handle);
        return status == ErrSecItemNotFound ? ErrSecSuccess : status;
    }

    private static Query BuildQuery(Native native, string account) => new(native, account);

    private sealed class Query : IDisposable
    {
        private readonly Native _native;
        private readonly CfString _service;
        private readonly CfString _account;
        private readonly CfDictionary _dictionary;

        public Query(Native native, string account)
        {
            _native = native;
            _service = new CfString(native, ServiceName);
            _account = new CfString(native, account);
            _dictionary = CfDictionary.Create(
                native,
                (native.KSecClass, native.KSecClassGenericPassword),
                (native.KSecAttrService, _service.Handle),
                (native.KSecAttrAccount, _account.Handle));
        }

        public IntPtr Handle => _dictionary.Handle;
        public IntPtr Service => _service.Handle;
        public IntPtr Account => _account.Handle;

        public void Dispose()
        {
            _dictionary.Dispose();
            _account.Dispose();
            _service.Dispose();
        }
    }

    private sealed class CfString : IDisposable
    {
        private readonly Native _native;

        public CfString(Native native, string value)
        {
            _native = native;
            var bytes = Encoding.UTF8.GetBytes(value);
            Handle = native.CFStringCreateWithBytes(
                IntPtr.Zero, bytes, bytes.Length, Native.KCfStringEncodingUtf8, false);
            if (Handle == IntPtr.Zero)
            {
                throw new InvalidOperationException("CFStringCreateWithBytes failed.");
            }
        }

        public IntPtr Handle { get; }

        public void Dispose() => _native.CFRelease(Handle);
    }

    private sealed class CfData : IDisposable
    {
        private readonly Native _native;

        public CfData(Native native, ReadOnlySpan<byte> bytes)
        {
            _native = native;
            Handle = native.CFDataCreate(IntPtr.Zero, bytes.ToArray(), bytes.Length);
            if (Handle == IntPtr.Zero)
            {
                throw new InvalidOperationException("CFDataCreate failed.");
            }
        }

        public IntPtr Handle { get; }

        public void Dispose() => _native.CFRelease(Handle);
    }

    private sealed class CfDictionary : IDisposable
    {
        private readonly Native _native;

        private CfDictionary(Native native, IntPtr handle)
        {
            _native = native;
            Handle = handle;
        }

        public IntPtr Handle { get; }

        public static CfDictionary Create(
            Native native, params (IntPtr Key, IntPtr Value)[] entries)
        {
            var dictionary = native.CFDictionaryCreateMutable(
                IntPtr.Zero, entries.Length, native.KCfTypeDictionaryKeyCallBacks,
                native.KCfTypeDictionaryValueCallBacks);
            if (dictionary == IntPtr.Zero)
            {
                throw new InvalidOperationException("CFDictionaryCreateMutable failed.");
            }

            foreach (var (key, value) in entries)
            {
                native.CFDictionarySetValue(dictionary, key, value);
            }

            return new CfDictionary(native, dictionary);
        }

        public void Dispose() => _native.CFRelease(Handle);
    }

    private sealed class Native
    {
        public const uint KCfStringEncodingUtf8 = 0x08000100;

        public Native()
        {
            var security = NativeLibrary.Load(SecurityFramework);
            var coreFoundation = NativeLibrary.Load(CoreFoundationFramework);

            KSecClass = ReadConstant(security, "kSecClass");
            KSecClassGenericPassword = ReadConstant(security, "kSecClassGenericPassword");
            KSecAttrService = ReadConstant(security, "kSecAttrService");
            KSecAttrAccount = ReadConstant(security, "kSecAttrAccount");
            KSecValueData = ReadConstant(security, "kSecValueData");
            KSecReturnData = ReadConstant(security, "kSecReturnData");
            KSecMatchLimit = ReadConstant(security, "kSecMatchLimit");
            KSecMatchLimitOne = ReadConstant(security, "kSecMatchLimitOne");
            KCfBooleanTrue = ReadConstant(coreFoundation, "kCFBooleanTrue");
            KCfTypeDictionaryKeyCallBacks =
                NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryKeyCallBacks");
            KCfTypeDictionaryValueCallBacks =
                NativeLibrary.GetExport(coreFoundation, "kCFTypeDictionaryValueCallBacks");

            SecItemAdd = Marshal.GetDelegateForFunctionPointer<SecItemAddDelegate>(
                NativeLibrary.GetExport(security, "SecItemAdd"));
            SecItemUpdate = Marshal.GetDelegateForFunctionPointer<SecItemUpdateDelegate>(
                NativeLibrary.GetExport(security, "SecItemUpdate"));
            SecItemCopyMatching =
                Marshal.GetDelegateForFunctionPointer<SecItemCopyMatchingDelegate>(
                    NativeLibrary.GetExport(security, "SecItemCopyMatching"));
            SecItemDelete = Marshal.GetDelegateForFunctionPointer<SecItemDeleteDelegate>(
                NativeLibrary.GetExport(security, "SecItemDelete"));
            CFStringCreateWithBytes =
                Marshal.GetDelegateForFunctionPointer<CFStringCreateWithBytesDelegate>(
                    NativeLibrary.GetExport(coreFoundation, "CFStringCreateWithBytes"));
            CFDataCreate = Marshal.GetDelegateForFunctionPointer<CFDataCreateDelegate>(
                NativeLibrary.GetExport(coreFoundation, "CFDataCreate"));
            CFDataGetLength = Marshal.GetDelegateForFunctionPointer<CFDataGetLengthDelegate>(
                NativeLibrary.GetExport(coreFoundation, "CFDataGetLength"));
            CFDataGetBytePtr = Marshal.GetDelegateForFunctionPointer<CFDataGetBytePtrDelegate>(
                NativeLibrary.GetExport(coreFoundation, "CFDataGetBytePtr"));
            CFDictionaryCreateMutable =
                Marshal.GetDelegateForFunctionPointer<CFDictionaryCreateMutableDelegate>(
                    NativeLibrary.GetExport(coreFoundation, "CFDictionaryCreateMutable"));
            CFDictionarySetValue =
                Marshal.GetDelegateForFunctionPointer<CFDictionarySetValueDelegate>(
                    NativeLibrary.GetExport(coreFoundation, "CFDictionarySetValue"));
            CFRelease = Marshal.GetDelegateForFunctionPointer<CFReleaseDelegate>(
                NativeLibrary.GetExport(coreFoundation, "CFRelease"));
        }

        public IntPtr KSecClass { get; }
        public IntPtr KSecClassGenericPassword { get; }
        public IntPtr KSecAttrService { get; }
        public IntPtr KSecAttrAccount { get; }
        public IntPtr KSecValueData { get; }
        public IntPtr KSecReturnData { get; }
        public IntPtr KSecMatchLimit { get; }
        public IntPtr KSecMatchLimitOne { get; }
        public IntPtr KCfBooleanTrue { get; }
        public IntPtr KCfTypeDictionaryKeyCallBacks { get; }
        public IntPtr KCfTypeDictionaryValueCallBacks { get; }

        public SecItemAddDelegate SecItemAdd { get; }
        public SecItemUpdateDelegate SecItemUpdate { get; }
        public SecItemCopyMatchingDelegate SecItemCopyMatching { get; }
        public SecItemDeleteDelegate SecItemDelete { get; }
        public CFStringCreateWithBytesDelegate CFStringCreateWithBytes { get; }
        public CFDataCreateDelegate CFDataCreate { get; }
        public CFDataGetLengthDelegate CFDataGetLength { get; }
        public CFDataGetBytePtrDelegate CFDataGetBytePtr { get; }
        public CFDictionaryCreateMutableDelegate CFDictionaryCreateMutable { get; }
        public CFDictionarySetValueDelegate CFDictionarySetValue { get; }
        public CFReleaseDelegate CFRelease { get; }

        private static IntPtr ReadConstant(IntPtr library, string name) =>
            Marshal.ReadIntPtr(NativeLibrary.GetExport(library, name));

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SecItemAddDelegate(IntPtr attributes, IntPtr result);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SecItemUpdateDelegate(IntPtr query, IntPtr attributesToUpdate);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SecItemCopyMatchingDelegate(IntPtr query, out IntPtr result);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int SecItemDeleteDelegate(IntPtr query);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr CFStringCreateWithBytesDelegate(
            IntPtr allocator, byte[] bytes, long length, uint encoding, bool external);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr CFDataCreateDelegate(
            IntPtr allocator, byte[] bytes, long length);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr CFDataGetLengthDelegate(IntPtr data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr CFDataGetBytePtrDelegate(IntPtr data);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate IntPtr CFDictionaryCreateMutableDelegate(
            IntPtr allocator, long capacity, IntPtr keyCallBacks, IntPtr valueCallBacks);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void CFDictionarySetValueDelegate(
            IntPtr dictionary, IntPtr key, IntPtr value);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate void CFReleaseDelegate(IntPtr cf);
    }
}

/// <summary>
/// Testable seam over <see cref="MacKeychainStore"/>: production wires
/// the real Keychain, tests wire an in-memory fake so classification
/// runs on Linux CI. Status codes only, never secret material.
/// </summary>
internal interface IMacKeychainStore
{
    int Set(string account, ReadOnlySpan<byte> secret);
    (int Status, byte[]? Secret) Get(string account);
    int Delete(string account);
}

internal sealed class RealMacKeychainStore : IMacKeychainStore
{
    public int Set(string account, ReadOnlySpan<byte> secret)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("Keychain custody is macOS-only.");
        }

        return MacKeychainStore.Set(account, secret);
    }

    public (int Status, byte[]? Secret) Get(string account)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("Keychain custody is macOS-only.");
        }

        return MacKeychainStore.Get(account);
    }

    public int Delete(string account)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("Keychain custody is macOS-only.");
        }

        return MacKeychainStore.Delete(account);
    }
}
