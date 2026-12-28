using System.Text.Json.Nodes;
using Raval.Core.Auth;

namespace Raval.Core.Security;

/// <summary>
/// A check on a settings save beyond the section's own permission: a section whose values hand out rights (the
/// directory's group and unit mappings, the directory server that vouches for accounts) refuses changes the saving
/// administrator could not make directly. The module that owns the section registers it
/// (<c>services.AddScoped&lt;ISettingsSaveGuard, …&gt;()</c>); PUT /api/admin/settings/{key} runs every guard before
/// anything is stored.
/// </summary>
public interface ISettingsSaveGuard
{
    /// <summary>Throws an <see cref="Http.ApiException"/> (403, 422) when <paramref name="who"/> may not save
    /// <paramref name="body"/> as <paramref name="section"/>; returns for sections it does not guard.</summary>
    Task Check(UserContext who, Type section, JsonNode body, CancellationToken ct);
}
