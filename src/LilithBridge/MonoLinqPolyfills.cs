// .NET 6-only LINQ operators that are absent from the Unity 2021.3 Mono BCL.
// They are extensions in System.Linq so existing source binds to them naturally
// on the MONO build; the IL2CPP net6.0 build keeps using the BCL implementations.
#if MONO
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace System.Collections.Generic
{
    // .NET 5+ ReferenceEqualityComparer is missing/inaccessible on the Mono BCL.
    internal sealed class ReferenceEqualityComparer : IEqualityComparer<object>, System.Collections.IEqualityComparer
    {
        internal static readonly ReferenceEqualityComparer Instance = new();
        private ReferenceEqualityComparer() { }
        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
        public int GetHashCode(object? obj) => RuntimeHelpers.GetHashCode(obj);
    }
}

namespace System.Linq
{
    internal static class MonoLinqCompat
    {
        public static IEnumerable<TSource> DistinctBy<TSource, TKey>(
            this IEnumerable<TSource> source, Func<TSource, TKey> keySelector)
            => DistinctBy(source, keySelector, null);

        public static IEnumerable<TSource> DistinctBy<TSource, TKey>(
            this IEnumerable<TSource> source, Func<TSource, TKey> keySelector, IEqualityComparer<TKey>? comparer)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (keySelector == null) throw new ArgumentNullException(nameof(keySelector));
            var seen = new HashSet<TKey>(comparer);
            foreach (var item in source)
                if (seen.Add(keySelector(item))) yield return item;
        }

        public static TSource? MaxBy<TSource, TKey>(this IEnumerable<TSource> source, Func<TSource, TKey> keySelector)
            => MaxBy(source, keySelector, null);

        public static TSource? MaxBy<TSource, TKey>(this IEnumerable<TSource> source, Func<TSource, TKey> keySelector, IComparer<TKey>? comparer)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            comparer ??= Comparer<TKey>.Default;
            using var e = source.GetEnumerator();
            if (!e.MoveNext()) return default;
            var best = e.Current;
            var bestKey = keySelector(best);
            while (e.MoveNext())
            {
                var candidateKey = keySelector(e.Current);
                if (comparer.Compare(candidateKey, bestKey) > 0) { best = e.Current; bestKey = candidateKey; }
            }
            return best;
        }

        public static TSource? MinBy<TSource, TKey>(this IEnumerable<TSource> source, Func<TSource, TKey> keySelector)
            => MinBy(source, keySelector, null);

        public static TSource? MinBy<TSource, TKey>(this IEnumerable<TSource> source, Func<TSource, TKey> keySelector, IComparer<TKey>? comparer)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            comparer ??= Comparer<TKey>.Default;
            using var e = source.GetEnumerator();
            if (!e.MoveNext()) return default;
            var best = e.Current;
            var bestKey = keySelector(best);
            while (e.MoveNext())
            {
                var candidateKey = keySelector(e.Current);
                if (comparer.Compare(candidateKey, bestKey) < 0) { best = e.Current; bestKey = candidateKey; }
            }
            return best;
        }

        public static IEnumerable<TSource[]> Chunk<TSource>(this IEnumerable<TSource> source, int size)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (size < 1) throw new ArgumentOutOfRangeException(nameof(size));
            return ChunkIterator(source, size);
        }

        private static IEnumerable<TSource[]> ChunkIterator<TSource>(IEnumerable<TSource> source, int size)
        {
            var buffer = new List<TSource>(size);
            foreach (var item in source)
            {
                buffer.Add(item);
                if (buffer.Count == size) { yield return buffer.ToArray(); buffer.Clear(); }
            }
            if (buffer.Count > 0) yield return buffer.ToArray();
        }
    }
}
#endif
