// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.ObjectModel;

namespace LinFan.App.Services;

/// <summary>
/// Seiteneffektfreie Helfer für die gefilterten Geräte-Tab-Listen: Teilstring-Suche über mehrere
/// Felder und ein In-place-Abgleich einer <see cref="ObservableCollection{T}"/> auf eine Quellsequenz
/// (nur bei Abweichung, damit gebundene Listen nicht unnötig aufgefrischt werden).
/// </summary>
internal static class FilteredListView
{
    /// <summary>Case-insensitive Teilstring-Suche über mehrere Felder (leerer/whitespace Suchtext matcht alles).</summary>
    public static bool Matches(string text, params string?[] fields)
    {
        string q = text.Trim();
        return fields.Any(f => f is not null && f.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Bringt eine Ziel-Collection auf den Inhalt von <paramref name="source"/> - nur bei Abweichung
    /// (kein unnötiges Auffrischen gebundener Listen). In-place Clear+Add genügt für die kleinen Geräte-Listen.</summary>
    public static void Sync<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        List<T> list = source.ToList();
        if (target.SequenceEqual(list))
            return;
        target.Clear();
        foreach (T item in list)
            target.Add(item);
    }

    /// <summary>
    /// Brings <paramref name="list"/> to the items and order of <paramref name="target"/> in place: gone items removed,
    /// kept ones moved, new ones inserted - never cleared, so a bound view keeps its containers (and their focus).
    /// </summary>
    public static void Reorder<T>(ObservableCollection<T> list, IReadOnlyList<T> target)
    {
        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (!target.Contains(list[i]))
                list.RemoveAt(i);
        }
        for (int i = 0; i < target.Count; i++)
        {
            if (i < list.Count && EqualityComparer<T>.Default.Equals(list[i], target[i]))
                continue;
            int at = list.IndexOf(target[i]);
            if (at >= 0)
                list.Move(at, i);
            else
                list.Insert(i, target[i]);
        }
    }
}
