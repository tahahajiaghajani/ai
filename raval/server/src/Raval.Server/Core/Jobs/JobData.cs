using System.Text.Json.Nodes;

namespace Raval.Core.Jobs;

/// <summary>
/// A job's data (its payload, result and progress) as the queue page shows it. Whoever manages the queue — the technical
/// operator, and a system administrator under separation of duties — holds no right to business data, and a job's data is
/// often a copy of it: a message's variables, a correlation key that is a national code, a recipient's name. So the page
/// shows the names of the fields and the length of lists, ids (a GUID names a record; reading the record takes the record's
/// own permission), and the values of the fields the job's handler names as describing the work
/// (<see cref="IJobHandler.ShownFields"/>, through <see cref="SecretMask"/>); every other value is
/// <see cref="SecretMask.Hidden"/>. The data itself is not changed (a copy is).
/// </summary>
public static class JobData
{
    /// <summary>In <see cref="IJobHandler.ShownFields"/>: every field of the kind describes the work (system jobs: a
    /// backup, the retention): all of it is shown, still through <see cref="SecretMask"/>.</summary>
    public const string All = "*";

    /// <summary>What the queue page shows of <paramref name="node"/> (null stays null). <paramref name="shown"/> holds paths
    /// of fields from the data's root, parts joined with a dot and lists left out (<c>name</c>, <c>items.id</c>); a field
    /// shown is shown whole.</summary>
    public static JsonNode? Show(JsonNode? node, IReadOnlySet<string>? shown)
    {
        if (node is null) return null;
        shown ??= Empty;
        return shown.Contains(All) ? SecretMask.Mask(node) : Walk(node, "", shown);
    }

    private static readonly IReadOnlySet<string> Empty = new HashSet<string>();

    private static JsonNode? Walk(JsonNode? node, string path, IReadOnlySet<string> shown)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonObject o:
            {
                var copy = new JsonObject();
                foreach (var (key, value) in o)
                {
                    var at = path.Length == 0 ? key : path + "." + key;
                    copy[key] = !shown.Contains(at) ? Walk(value, at, shown)
                        // a field the handler names is still not shown when its own name says it holds a secret
                        : value is null ? null : SecretMask.IsSecretName(key) ? JsonValue.Create(SecretMask.Hidden) : SecretMask.Mask(value);
                }
                return copy;
            }
            case JsonArray a:
                return new JsonArray(a.Select(v => Walk(v, path, shown)).ToArray());
            case JsonValue v when v.TryGetValue<string>(out var s) && Guid.TryParseExact(s, "D", out _):
                return JsonValue.Create(s);
            default:
                return JsonValue.Create(SecretMask.Hidden);
        }
    }
}
