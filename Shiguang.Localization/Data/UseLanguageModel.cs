using System.Text.Json.Serialization;

namespace FuX.Core.Aot.Localization.Data;

/// <summary>
///     Serializable user language preference.
/// </summary>
public sealed class UseLanguageModel
{
    public UseLanguageModel()
    {
    }

    public UseLanguageModel(LanguageType languageType)
    {
        LanguageType = languageType;
    }

    [JsonConverter(typeof(JsonStringEnumConverter<LanguageType>))]
    public LanguageType LanguageType { get; set; } = LanguageType.zh;
}
