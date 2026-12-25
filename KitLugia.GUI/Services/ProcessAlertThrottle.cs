using System;
using System.Collections.Generic;

namespace KitLugia.GUI.Services;

/// <summary>
/// Shared notification throttle for Smart Alerts and AntiLeak.
/// Monitoring is deliberately outside this class: a rejected reservation only
/// suppresses delivery, never sampling or condition tracking.
/// </summary>
public sealed class ProcessAlertThrottle
{
    public static readonly TimeSpan InstanceCategoryCooldown = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan GlobalCooldown = TimeSpan.FromSeconds(60);

    private readonly object _sync = new();
    private readonly Dictionary<(ProcessAlertIdentity Identity, string Category), DateTime> _lastByIdentityCategory = new();
    private DateTime _lastGlobalUtc = DateTime.MinValue;

    public bool TryReserve(ProcessAlertIdentity identity, string category, DateTime nowUtc, out string reason)
    {
        return TryReserveBatch(identity, new[] { category }, nowUtc, out _, out reason);
    }

    public bool TryReserveBatch(ProcessAlertIdentity identity, IReadOnlyCollection<string> categories,
        DateTime nowUtc, out List<string> reservedCategories, out string reason)
    {
        if (categories == null) throw new ArgumentNullException(nameof(categories));
        if (categories.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("A categoria é obrigatória.", nameof(categories));

        lock (_sync)
        {
            reservedCategories = new List<string>();
            foreach (var category in categories.Distinct(StringComparer.Ordinal))
            {
                var key = (identity, category);
                if (!_lastByIdentityCategory.TryGetValue(key, out var lastCategoryUtc) ||
                    nowUtc - lastCategoryUtc >= InstanceCategoryCooldown)
                    reservedCategories.Add(category);
            }

            if (reservedCategories.Count == 0)
            {
                reason = "cooldown de 5 minutos da categoria para esta instância";
                return false;
            }
            if (nowUtc - _lastGlobalUtc < GlobalCooldown)
            {
                reservedCategories.Clear();
                reason = "espaçamento global de 60 segundos";
                return false;
            }

            foreach (var category in reservedCategories)
                _lastByIdentityCategory[(identity, category)] = nowUtc;
            _lastGlobalUtc = nowUtc;
            reason = string.Empty;
            return true;
        }
    }

    public void RemoveInstance(ProcessAlertIdentity identity)
    {
        lock (_sync)
        {
            var stale = new List<(ProcessAlertIdentity Identity, string Category)>();
            foreach (var key in _lastByIdentityCategory.Keys)
                if (key.Identity == identity) stale.Add(key);
            foreach (var key in stale) _lastByIdentityCategory.Remove(key);
        }
    }

    public int PruneExpired(DateTime nowUtc)
    {
        lock (_sync)
        {
            var expired = new List<(ProcessAlertIdentity Identity, string Category)>();
            foreach (var pair in _lastByIdentityCategory)
                if (nowUtc - pair.Value >= InstanceCategoryCooldown)
                    expired.Add(pair.Key);
            foreach (var key in expired) _lastByIdentityCategory.Remove(key);
            return expired.Count;
        }
    }
}

public readonly record struct ProcessAlertIdentity(int ProcessId, long CreationTimeUtcTicks);
