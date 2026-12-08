using Microsoft.AspNetCore.Http;
using System.Text.Json.Serialization;

namespace JetFlow.UI;

public enum SkinTypes
{
    Cerulean, Cosmo, Cyborg, Dark, Darkly, Default, Flatly, Journal, Light,
    Litera, Lumen, Lux, Materia, Minty, Morph, Pulse, Quartz, Sandstone, Simplex,
    Sketchy, Slate, Solar, Spacelab, Superhero, United, Vapor, Yeti, Zephyr
};

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum Permissions
{
    AccessNamespace,
    ModifyNamespaces,
    ModifyArguments,
    ModifySchedules,
    CancelWorkflows
}

public sealed record JetflowUIConfig
{
    public string? DefaultNamespace { get; init; } = null;
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public SkinTypes Skin { get; init; } = SkinTypes.Lumen;
    [JsonIgnore()]
    public Func<HttpContext, Permissions, string?, ValueTask<bool>>? CheckNamespacePermission { get; init; } = null;
}
