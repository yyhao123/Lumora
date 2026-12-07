using System.Reflection;
using System.Resources;

namespace FuX.Core.Aot.Localization;

/// <summary>
///     Identifies a RESX resource set and its explicitly anchored owning assembly.
/// </summary>
public sealed class LanguageModel
{
    public LanguageModel(string source, string dictionary, Type resourceAnchorType)
        : this(source, dictionary, resourceAnchorType?.Assembly ?? throw new ArgumentNullException(nameof(resourceAnchorType)))
    {
    }

    public LanguageModel(string source, string dictionary, Assembly resourceAssembly)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(dictionary);
        ArgumentNullException.ThrowIfNull(resourceAssembly);

        Source = source;
        Dictionary = dictionary;
        ResourceAssembly = resourceAssembly;
    }

    public string Source { get; }

    public string Dictionary { get; }

    public Assembly ResourceAssembly { get; }

    public string ResourceBaseName => $"{Source}.{Dictionary}";

    public string Catalog => ResourceBaseName;

    #region Public Methods

    public ResourceManager CreateResourceManager()
    {
        return new ResourceManager(ResourceBaseName, ResourceAssembly);
    }

    public static LanguageModel Create<TResourceAnchor>(string source, string dictionary)
    {
        return new LanguageModel(source, dictionary, typeof(TResourceAnchor).Assembly);
    }

    public static LanguageModel Create(Type resourceAnchorType, string source, string dictionary)
    {
        ArgumentNullException.ThrowIfNull(resourceAnchorType);
        return new LanguageModel(source, dictionary, resourceAnchorType.Assembly);
    }

    /// <summary>
    ///     Creates a model using the package convention
    ///     <c>{TResourceAnchor.Namespace}.Localization.Resources.Strings</c>.
    /// </summary>
    public static LanguageModel Create<TResourceAnchor>()
    {
        var anchorNamespace = typeof(TResourceAnchor).Namespace;
        if (string.IsNullOrWhiteSpace(anchorNamespace))
            throw new InvalidOperationException($"The resource anchor '{typeof(TResourceAnchor).FullName}' must have a namespace.");

        return Create<TResourceAnchor>($"{anchorNamespace}.Localization.Resources", "Strings");
    }

    public override string ToString()
    {
        return ResourceBaseName;
    }

    #endregion
}
