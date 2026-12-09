using System.Text.Json.Serialization;

namespace Shiguang.Core.About;

/// <summary>
/// Source-generated JSON metadata for the license catalog
/// (trimming phase 2). The pre-migration reader used reflection with
/// <c>PropertyNameCaseInsensitive = true</c>; the generated context
/// carries exactly that one option and nothing else, so parsing of
/// the generated licenses.json is unchanged (the DTO's
/// <c>fullText</c> name override is attribute-driven and honored by
/// the generator).
/// </summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(List<LicenseEntryDto>))]
internal sealed partial class LicenseJsonContext : JsonSerializerContext;
