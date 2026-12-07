using System.Collections.Frozen;
using System.Globalization;
using System.Resources;

namespace FuX.Core.Aot.Localization;

public sealed class LocalizationCultureChangedEventArgs : EventArgs
{
    internal LocalizationCultureChangedEventArgs(CultureInfo previousCulture, CultureInfo currentCulture)
    {
        PreviousCulture = previousCulture;
        CurrentCulture = currentCulture;
    }

    public CultureInfo PreviousCulture { get; }

    public CultureInfo CurrentCulture { get; }
}

/// <summary>
///     Provides ResourceManager-backed strings and observable culture changes without reflection binding.
/// </summary>
public sealed class LocalizationService : IFuXLocalizer
{
    public const string DefaultCatalog = "Default";

    private readonly object _gate = new();

    private readonly Dictionary<string, Dictionary<string, FrozenDictionary<string, string>>> _catalogs = new(StringComparer.Ordinal);

    private readonly Dictionary<long, ObserverRegistration> _observers = [];

    private readonly SortedSet<string> _moduleCatalogs = new(StringComparer.Ordinal);

    private CultureInfo _currentCulture = CultureInfo.ReadOnly((CultureInfo)CultureInfo.CurrentUICulture.Clone());

    private CultureInfo _neutralCulture = CultureInfo.GetCultureInfo("zh-CN");

    private readonly Dictionary<string, ResourceManager> _resourceManagers = new(StringComparer.Ordinal);

    private long _nextObserverId;

    private LocalizationService()
    {
    }

    public event EventHandler<LocalizationCultureChangedEventArgs>? CultureChanged;

    public event EventHandler? TranslationsChanged;

    public static LocalizationService Instance { get; } = new();

    /// <summary>
    ///     When true, culture changes also affect number/date formatting. UI culture is always updated.
    /// </summary>
    public bool ApplyToCurrentProcess { get; set; }

    public LanguageType CurrentLanguage => CurrentCulture.GetLanguageType();

    public CultureInfo CurrentCulture
    {
        get
        {
            lock (_gate)
            {
                return _currentCulture;
            }
        }
        set => SetCulture(value);
    }

  

    #region Public Methods

    /// <summary>
    ///     Configures resources owned by the consuming application or another explicitly selected assembly.
    /// </summary>
    public void ConfigureResources(ResourceManager resourceManager, CultureInfo? neutralCulture = null)
    {
        RegisterResourceManager(DefaultCatalog, resourceManager, neutralCulture, useAsDefault: false, includeInDefaultLookup: false);
    }

    /// <summary>
    ///     Configures a model as both the default resource set and an addressable named catalog.
    /// </summary>
    public void ConfigureResources(LanguageModel languageModel, CultureInfo? neutralCulture = null)
    {
        ArgumentNullException.ThrowIfNull(languageModel);
        RegisterResourceManager(languageModel.Catalog, languageModel.CreateResourceManager(), neutralCulture, useAsDefault: true, includeInDefaultLookup: false);
    }

    /// <summary>
    ///     Registers an additional model by catalog without replacing the default resource set.
    /// </summary>
    public void RegisterResources(LanguageModel languageModel, CultureInfo? neutralCulture = null)
    {
        ArgumentNullException.ThrowIfNull(languageModel);
        RegisterResourceManager(languageModel.Catalog, languageModel.CreateResourceManager(), neutralCulture, useAsDefault: false, includeInDefaultLookup: false);
    }

    /// <summary>
    ///     Registers a class-library resource set in the default lookup chain without replacing
    ///     the application's default resource set.
    /// </summary>
    internal void RegisterModuleResources(LanguageModel languageModel)
    {
        ArgumentNullException.ThrowIfNull(languageModel);
        RegisterResourceManager(languageModel.Catalog, languageModel.CreateResourceManager(), neutralCulture: null, useAsDefault: false, includeInDefaultLookup: true);
    }

    public string GetString(string key)
    {
        return TryGetString(key, out var value) ? value : key;
    }

    public string GetString(string key, LanguageModel languageModel)
    {
        ArgumentNullException.ThrowIfNull(languageModel);
        return TryGetString(key, out var value, languageModel) ? value : key;
    }

    public string GetFormatString(string key, params object?[] args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(args);

        return GetFormatStringCore(key, DefaultCatalog, args);
    }

    public string GetString(string key, LanguageModel languageModel, params object?[] args)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(languageModel);
        ArgumentNullException.ThrowIfNull(args);

        return GetFormatStringCore(key, languageModel.Catalog, args, languageModel);
    }

    public bool TryGetString(string key, out string value, string? catalog = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var catalogName = NormalizeCatalog(catalog);

        lock (_gate)
        {
            return TryGetStringCore(key, catalogName, _currentCulture, out value);
        }
    }

    public bool TryGetString(string key, out string value, LanguageModel languageModel)
    {
        ArgumentNullException.ThrowIfNull(languageModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        lock (_gate)
        {
            EnsureResourceManagerLocked(languageModel);
            return TryGetStringCore(key, languageModel.Catalog, _currentCulture, out value);
        }
    }

    public string GetFormatString(string key, LanguageModel languageModel, params object?[] args)
    {
        return GetFormatStringCore(key, languageModel.Catalog, args, languageModel);
    }

    public IObservable<string> Observe(string key)
    {
        return Observe(key, catalog: null);
    }

    public IObservable<string> Observe(string key, string? catalog = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new LocalizationObservable(this, key, NormalizeCatalog(catalog));
    }

    public IObservable<string> Observe(string key, LanguageModel languageModel)
    {
        ArgumentNullException.ThrowIfNull(languageModel);

        lock (_gate)
        {
            EnsureResourceManagerLocked(languageModel);
        }

        return Observe(key, languageModel.Catalog);
    }

    public void SetCulture(CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        var next = CultureInfo.ReadOnly((CultureInfo)culture.Clone());
        CultureInfo previous;

        lock (_gate)
        {
            previous = _currentCulture;
            if (previous.Equals(next))
            {
                ApplyProcessCulture(next);
                return;
            }

            _currentCulture = next;
            ApplyProcessCulture(next);
            NotifyObserversLocked();
        }

        TranslationsChanged?.Invoke(this, EventArgs.Empty);
        CultureChanged?.Invoke(this, new LocalizationCultureChangedEventArgs(previous, next));
    }

    #endregion

    #region Internal Methods

    internal void AddResources(CultureInfo culture, IEnumerable<KeyValuePair<string, string>> values, string? catalog = null, bool replace = false)
    {
        ArgumentNullException.ThrowIfNull(culture);
        ArgumentNullException.ThrowIfNull(values);
        var catalogName = NormalizeCatalog(catalog);
        var snapshot = values.ToFrozenDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);

        lock (_gate)
        {
            if (!_catalogs.TryGetValue(catalogName, out var cultures))
            {
                cultures = new Dictionary<string, FrozenDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                _catalogs.Add(catalogName, cultures);
            }

            if (!replace && cultures.ContainsKey(culture.Name))
                throw new InvalidOperationException($"Culture '{culture.Name}' is already registered for catalog '{catalogName}'.");

            cultures[culture.Name] = snapshot;
            NotifyObserversLocked();
        }

        TranslationsChanged?.Invoke(this, EventArgs.Empty);
    }

    #endregion

    public bool SetLanguage(LanguageType language)
    {
        try
        {
            SetCulture(language.GetCultureInfo());
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    public void RegisterModule(LanguageModel languageModel)
    {
        RegisterModuleResources(languageModel);
    }

    #region Private Methods

    private string GetFormatStringCore(string key, string catalog, object?[] args, LanguageModel? languageModel = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(args);

        lock (_gate)
        {
            if (languageModel is not null) EnsureResourceManagerLocked(languageModel);

            var catalogName = NormalizeCatalog(catalog);
            var format = TryGetStringCore(key, catalogName, _currentCulture, out var value) ? value : key;

            try
            {
                return string.Format(_currentCulture, format, args);
            }
            catch (FormatException)
            {
                return format;
            }
        }
    }

    private void RegisterResourceManager(string catalog, ResourceManager resourceManager, CultureInfo? neutralCulture, bool useAsDefault, bool includeInDefaultLookup)
    {
        ArgumentNullException.ThrowIfNull(resourceManager);
        var catalogName = NormalizeCatalog(catalog);

        lock (_gate)
        {
            SetNeutralCulture(neutralCulture);
            if (useAsDefault) _resourceManagers[DefaultCatalog] = resourceManager;
            _resourceManagers[catalogName] = resourceManager;
            if (includeInDefaultLookup) _moduleCatalogs.Add(catalogName);
            NotifyObserversLocked();
        }

        TranslationsChanged?.Invoke(this, EventArgs.Empty);
    }

    private IDisposable Subscribe(string key, string catalog, IObserver<string> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);

        lock (_gate)
        {
            var id = ++_nextObserverId;
            _observers.Add(id, new ObserverRegistration(key, catalog, new WeakReference<IObserver<string>>(observer)));

            try
            {
                observer.OnNext(GetStringCore(key, catalog, _currentCulture));
            }
            catch
            {
                _observers.Remove(id);
                throw;
            }

            return new Subscription(this, id);
        }
    }

    private void Unsubscribe(long id)
    {
        lock (_gate)
        {
            _observers.Remove(id);
        }
    }

    private string GetStringCore(string key, string catalog, CultureInfo culture)
    {
        return TryGetStringCore(key, catalog, culture, out var value) ? value : key;
    }

    private bool TryGetStringCore(string key, string catalog, CultureInfo culture, out string value)
    {
        if (TryGetCatalogStringCore(key, catalog, culture, out value)) return true;

        if (string.Equals(catalog, DefaultCatalog, StringComparison.Ordinal))
            foreach (var moduleCatalog in _moduleCatalogs)
                if (TryGetCatalogStringCore(key, moduleCatalog, culture, out value))
                    return true;

        value = string.Empty;
        return false;
    }

    private bool TryGetCatalogStringCore(string key, string catalog, CultureInfo culture, out string value)
    {
        if (_catalogs.TryGetValue(catalog, out var cultures))
            foreach (var cultureName in GetFallbackChain(culture, _neutralCulture))
                if (cultures.TryGetValue(cultureName, out var strings) && strings.TryGetValue(key, out value!))
                    return true;

        if (_resourceManagers.TryGetValue(catalog, out var resourceManager))
            try
            {
                var resource = resourceManager.GetString(key, culture);
                if (resource is not null)
                {
                    value = resource;
                    return true;
                }
            }
            catch (MissingManifestResourceException)
            {
                // A package can be used before the host configures its ResourceManager.
            }

        value = string.Empty;
        return false;
    }

    private void EnsureResourceManagerLocked(LanguageModel languageModel)
    {
        if (!_resourceManagers.ContainsKey(languageModel.Catalog))
            _resourceManagers.Add(languageModel.Catalog, languageModel.CreateResourceManager());
    }

    private void NotifyObserversLocked()
    {
        foreach (var (id, registration) in _observers.ToArray())
            if (registration.Observer.TryGetTarget(out var observer))
                observer.OnNext(GetStringCore(registration.Key, registration.Catalog, _currentCulture));
            else
                _observers.Remove(id);
    }

    private void ApplyProcessCulture(CultureInfo culture)
    {
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;

        if (ApplyToCurrentProcess)
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.DefaultThreadCurrentCulture = culture;
        }
    }

    private void SetNeutralCulture(CultureInfo? neutralCulture)
    {
        if (neutralCulture is not null) _neutralCulture = CultureInfo.ReadOnly((CultureInfo)neutralCulture.Clone());
    }

    private static string NormalizeCatalog(string? catalog)
    {
        catalog ??= DefaultCatalog;
        ArgumentException.ThrowIfNullOrWhiteSpace(catalog);
        return catalog;
    }

    private static IEnumerable<string> GetFallbackChain(CultureInfo requested, CultureInfo neutral)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var culture = requested; culture is not null; culture = GetParent(culture))
            if (names.Add(culture.Name))
                yield return culture.Name;

        for (var culture = neutral; culture is not null; culture = GetParent(culture))
            if (names.Add(culture.Name))
                yield return culture.Name;
    }

    private static CultureInfo? GetParent(CultureInfo culture)
    {
        return culture.Equals(CultureInfo.InvariantCulture) || culture.Parent.Equals(culture) ? null : culture.Parent;
    }

    #endregion

    private sealed record ObserverRegistration(string Key, string Catalog, WeakReference<IObserver<string>> Observer);

    private sealed class LocalizationObservable(LocalizationService service, string key, string catalog) : IObservable<string>
    {
        public IDisposable Subscribe(IObserver<string> observer)
        {
            return service.Subscribe(key, catalog, observer);
        }
    }

    private sealed class Subscription(LocalizationService service, long id) : IDisposable
    {
        private LocalizationService? _service = service;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _service, null);
            owner?.Unsubscribe(id);
        }
    }
}
