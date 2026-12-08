namespace Launcher.Catalog;

/// <summary>
/// A declared retirement between two trusted signing keys: once a launcher has accepted one valid catalog
/// signed with <see cref="RetiringKeyId"/>, it refuses <see cref="RetiredKeyId"/> for good (owner decision
/// 2026-12-08, "backup retires prod key"). The relation is about key IDs, because the launcher's durable
/// signed-revision records are kept per key ID; it applies only between keys a source trusts.
/// </summary>
public sealed class CatalogKeyRetirement
{
    public CatalogKeyRetirement(string retiringKeyId, string retiredKeyId)
    {
        if (!CatalogSignatures.IsValidKeyId(retiringKeyId))
        {
            throw new ArgumentException("The retiring key ID is not valid.", nameof(retiringKeyId));
        }

        if (!CatalogSignatures.IsValidKeyId(retiredKeyId))
        {
            throw new ArgumentException("The retired key ID is not valid.", nameof(retiredKeyId));
        }

        if (string.Equals(retiringKeyId, retiredKeyId, StringComparison.Ordinal))
        {
            throw new ArgumentException("A key cannot retire itself.", nameof(retiredKeyId));
        }

        RetiringKeyId = retiringKeyId;
        RetiredKeyId = retiredKeyId;
    }

    /// <summary>The key whose first accepted catalog retires <see cref="RetiredKeyId"/>.</summary>
    public string RetiringKeyId { get; }

    /// <summary>The key that is refused once <see cref="RetiringKeyId"/> has signed an accepted catalog.</summary>
    public string RetiredKeyId { get; }

    /// <summary>
    /// The retirements of <paramref name="declared"/> whose two keys are both among
    /// <paramref name="trustedKeys"/> (by key ID), as a read-only list. Throws when the relations among the
    /// trusted keys form a cycle (then every key of the cycle could end up retired) or repeat a pair.
    /// </summary>
    public static IReadOnlyList<CatalogKeyRetirement> Among(
        IReadOnlyCollection<CatalogSigningKey> trustedKeys,
        IReadOnlyCollection<CatalogKeyRetirement> declared)
    {
        ArgumentNullException.ThrowIfNull(trustedKeys);
        ArgumentNullException.ThrowIfNull(declared);
        var ids = trustedKeys.Select(key => key.KeyId).ToHashSet(StringComparer.Ordinal);
        var applicable = declared
            .Where(retirement => retirement is not null
                && ids.Contains(retirement.RetiringKeyId)
                && ids.Contains(retirement.RetiredKeyId))
            .ToArray();

        var pairs = new HashSet<(string, string)>();
        foreach (var retirement in applicable)
        {
            if (!pairs.Add((retirement.RetiringKeyId, retirement.RetiredKeyId)))
            {
                throw new ArgumentException("A key retirement is declared twice.", nameof(declared));
            }
        }

        // Acyclic: no key can reach itself through "retires".
        foreach (var start in applicable.Select(retirement => retirement.RetiringKeyId).Distinct(StringComparer.Ordinal))
        {
            var reached = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>([start]);
            while (pending.TryPop(out var current))
            {
                foreach (var next in applicable.Where(r => string.Equals(r.RetiringKeyId, current, StringComparison.Ordinal)))
                {
                    if (string.Equals(next.RetiredKeyId, start, StringComparison.Ordinal))
                    {
                        throw new ArgumentException("The key retirements form a cycle.", nameof(declared));
                    }

                    if (reached.Add(next.RetiredKeyId))
                    {
                        pending.Push(next.RetiredKeyId);
                    }
                }
            }
        }

        return Array.AsReadOnly(applicable);
    }
}
