using System;
using System.Collections.Generic;
using System.Linq;

namespace LoadOrderManager;

internal static class LoadOrderSort
{
    private static readonly string[] LibraryKeywords =
        { "lib", "base", "core", "framework", "common", "api", "helper", "toolkit" };

    // Use the same total order on every player's machine, including equal display names.
    public static int CompareNames(LoadOrderEntry a, LoadOrderEntry b)
    {
        var byName = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        if (byName != 0) return byName;
        var byId = StringComparer.OrdinalIgnoreCase.Compare(a.Id, b.Id);
        if (byId != 0) return byId;
        var byExactId = StringComparer.Ordinal.Compare(a.Id, b.Id);
        return byExactId != 0 ? byExactId : a.Source.CompareTo(b.Source);
    }

    private static bool LooksLikeLibrary(string text) =>
        LibraryKeywords.Any(word => text.StartsWith(word, StringComparison.OrdinalIgnoreCase)
                                 || text.EndsWith(word, StringComparison.OrdinalIgnoreCase));

    /// <summary>Sort in place and return the number of entries blocked by dependency cycles.</summary>
    public static int SmartSort(List<LoadOrderEntry> entries)
    {
        // The index in this canonical list is also a unique priority for Kahn's algorithm.
        var ranked = entries
            .OrderByDescending(e => LooksLikeLibrary(e.Id) || LooksLikeLibrary(e.Name))
            .ThenBy(e => e, Comparer<LoadOrderEntry>.Create(CompareNames))
            .ToArray();

        // A dependency identifies a mod by id only. Account for both local and Workshop
        // copies, regardless of the order in which they were discovered.
        var providers = Enumerable.Range(0, ranked.Length)
            .ToLookup(i => ranked[i].Id, StringComparer.OrdinalIgnoreCase);
        var pending = new int[ranked.Length];
        var dependents = new List<int>?[ranked.Length];
        var ready = new PriorityQueue<int, int>();
        for (var i = 0; i < ranked.Length; i++)
        {
            foreach (var id in ranked[i].Dependencies.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                foreach (var provider in providers[id])
                {
                    (dependents[provider] ??= new List<int>()).Add(i);
                    pending[i]++;
                }
            }
            if (pending[i] == 0) ready.Enqueue(i, i);
        }

        entries.Clear();
        while (ready.TryDequeue(out var next, out _))
        {
            entries.Add(ranked[next]);
            if (dependents[next] is not { } children) continue;
            foreach (var child in children)
            {
                if (--pending[child] == 0) ready.Enqueue(child, child);
            }
        }

        var blocked = ranked.Length - entries.Count;
        if (blocked > 0)
        {
            for (var i = 0; i < ranked.Length; i++)
            {
                if (pending[i] > 0) entries.Add(ranked[i]);
            }
        }
        return blocked;
    }
}
