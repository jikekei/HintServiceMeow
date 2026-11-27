namespace HintServiceMeow.Core.Models
{
    using System;
    using System.Collections.Generic;
    using System.Collections.Specialized;
    using System.Threading;
    using HintServiceMeow.Core.Models.Hints;

    /// <summary>
    /// The collection of hints. This class is used to store and manage hints in PlayerDisplay.
    /// HintList are used for API and HintGroup are used for internal usage.
    /// </summary>
    public class HintCollection : INotifyCollectionChanged
    {
        private readonly object collectionLock = new();
        private readonly Dictionary<string, List<AbstractHint>> hintGroups = new();

        private IReadOnlyList<IReadOnlyList<AbstractHint>>? allGroupsCache;
        private IReadOnlyList<AbstractHint>? allHintsCache;
        private long version;

        /// <summary>
        /// Occurs when the hint collection is modified (hints added, removed, or cleared).
        /// </summary>
        public event NotifyCollectionChangedEventHandler? CollectionChanged;

        /// <summary>
        /// Gets a read-only list of all hint groups, where each group corresponds to a registered assembly.
        /// </summary>
        public IReadOnlyList<IReadOnlyList<AbstractHint>> AllGroups
        {
            get
            {
                IReadOnlyList<IReadOnlyList<AbstractHint>>? snapshot = Volatile.Read(ref allGroupsCache);
                if (snapshot is not null)
                    return snapshot;

                lock (collectionLock)
                {
                    if (allGroupsCache is not null)
                        return allGroupsCache;

                    int groupCount = hintGroups.Count;
                    if (groupCount == 0)
                    {
                        snapshot = Array.Empty<IReadOnlyList<AbstractHint>>();
                    }
                    else
                    {
                        IReadOnlyList<AbstractHint>[] groups = new IReadOnlyList<AbstractHint>[groupCount];
                        int idx = 0;
                        foreach (List<AbstractHint> group in hintGroups.Values)
                        {
                            groups[idx++] = group.Count == 0 ? Array.Empty<AbstractHint>() : group.ToArray();
                        }

                        snapshot = groups;
                    }

                    Volatile.Write(ref allGroupsCache, snapshot);
                    return snapshot;
                }
            }
        }

        /// <summary>
        /// Gets a read-only flat list of all hints across all groups.
        /// </summary>
        public IReadOnlyList<AbstractHint> AllHints
        {
            get
            {
                IReadOnlyList<AbstractHint>? snapshot = Volatile.Read(ref allHintsCache);
                if (snapshot is not null)
                    return snapshot;

                lock (collectionLock)
                {
                    if (allHintsCache is not null)
                        return allHintsCache;

                    int totalCount = 0;
                    foreach (List<AbstractHint> group in hintGroups.Values)
                        totalCount += group.Count;

                    if (totalCount == 0)
                    {
                        snapshot = Array.Empty<AbstractHint>();
                    }
                    else
                    {
                        AbstractHint[] flat = new AbstractHint[totalCount];
                        int offset = 0;
                        foreach (List<AbstractHint> group in hintGroups.Values)
                        {
                            int count = group.Count;
                            if (count > 0)
                            {
                                group.CopyTo(0, flat, offset, count);
                                offset += count;
                            }
                        }

                        snapshot = flat;
                    }

                    Volatile.Write(ref allHintsCache, snapshot);
                    return snapshot;
                }
            }
        }

        internal long Version => Volatile.Read(ref version);

        /// <summary>
        /// Retrieves hints belonging to the specified assembly, or all hints if <paramref name="assemblyName"/> is <see langword="null"/>.
        /// </summary>
        /// <param name="assemblyName">The assembly name used to filter hints, or <see langword="null"/> to retrieve all hints.</param>
        /// <returns>A read-only list of matching hints.</returns>
        public IReadOnlyList<AbstractHint> GetHints(string? assemblyName)
        {
            if (assemblyName is null)
                return AllHints;

            lock (collectionLock)
            {
                if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> collection) || collection.Count == 0)
                    return Array.Empty<AbstractHint>();

                return collection.ToArray();
            }
        }

        /// <summary>
        /// Retrieves hints belonging to the specified assembly that satisfy the given predicate.
        /// </summary>
        /// <param name="assemblyName">The assembly name used to filter hints.</param>
        /// <param name="predicate">A function to further filter hints within the assembly group.</param>
        /// <returns>A read-only list of hints that match both the assembly name and the predicate.</returns>
        public IReadOnlyList<AbstractHint> GetHints(string assemblyName, Func<AbstractHint, bool> predicate)
        {
            IReadOnlyList<AbstractHint> snapshot = GetHints(assemblyName);
            int count = snapshot.Count;
            if (count == 0)
                return Array.Empty<AbstractHint>();

            List<AbstractHint>? matched = null;
            for (int i = 0; i < count; i++)
            {
                AbstractHint hint = snapshot[i];
                if (predicate(hint))
                {
                    matched ??= new List<AbstractHint>(4);
                    matched.Add(hint);
                }
            }

            return matched is null ? Array.Empty<AbstractHint>() : matched.ToArray();
        }

        internal AbstractHint? FindFirstById(string assemblyName, string id)
        {
            lock (collectionLock)
            {
                if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> collection))
                    return null;

                for (int i = 0; i < collection.Count; i++)
                {
                    AbstractHint hint = collection[i];
                    if (string.Equals(hint.Id, id, StringComparison.Ordinal))
                        return hint;
                }

                return null;
            }
        }

        internal AbstractHint? FindFirstByGuid(string assemblyName, Guid guid)
        {
            lock (collectionLock)
            {
                if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> collection))
                    return null;

                for (int i = 0; i < collection.Count; i++)
                {
                    AbstractHint hint = collection[i];
                    if (hint.Guid == guid)
                        return hint;
                }

                return null;
            }
        }

        internal IReadOnlyList<AbstractHint> GetHintsById(string assemblyName, string id)
        {
            lock (collectionLock)
            {
                if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> collection) || collection.Count == 0)
                    return Array.Empty<AbstractHint>();

                List<AbstractHint>? matched = null;
                for (int i = 0; i < collection.Count; i++)
                {
                    AbstractHint hint = collection[i];
                    if (string.Equals(hint.Id, id, StringComparison.Ordinal))
                    {
                        matched ??= new List<AbstractHint>(4);
                        matched.Add(hint);
                    }
                }

                return matched is null ? Array.Empty<AbstractHint>() : matched.ToArray();
            }
        }

        internal void AddHint(string assemblyName, AbstractHint hint)
        {
            lock (collectionLock)
            {
                if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> collection))
                {
                    collection = new List<AbstractHint>(4);
                    hintGroups.Add(assemblyName, collection);
                }

                collection.Add(hint);
                InvalidateCachesLocked();
            }

            RaiseCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, hint));
        }

        internal void AddHints(string assemblyName, IReadOnlyList<AbstractHint> hints)
        {
            int count = hints.Count;
            if (count == 0)
                return;

            lock (collectionLock)
            {
                if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> collection))
                {
                    collection = new List<AbstractHint>(Math.Max(4, count));
                    hintGroups.Add(assemblyName, collection);
                }

                for (int i = 0; i < count; i++)
                {
                    collection.Add(hints[i]);
                }

                InvalidateCachesLocked();
            }

            RaiseCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }

        internal int RemoveHints(string? assemblyName, IReadOnlyList<AbstractHint> hints)
        {
            int count = hints.Count;
            if (count == 0)
                return 0;

            int removedCount = 0;

            lock (collectionLock)
            {
                if (assemblyName is null)
                {
                    List<string>? emptyKeys = null;
                    foreach (KeyValuePair<string, List<AbstractHint>> kvp in hintGroups)
                    {
                        List<AbstractHint> group = kvp.Value;
                        for (int i = 0; i < count; i++)
                        {
                            if (group.Remove(hints[i]))
                                removedCount++;
                        }

                        if (group.Count == 0)
                        {
                            emptyKeys ??= new List<string>(2);
                            emptyKeys.Add(kvp.Key);
                        }
                    }

                    if (emptyKeys is not null)
                    {
                        for (int i = 0; i < emptyKeys.Count; i++)
                            hintGroups.Remove(emptyKeys[i]);
                    }
                }
                else
                {
                    if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> assemblyCollection))
                        return 0;

                    for (int i = 0; i < count; i++)
                    {
                        if (assemblyCollection.Remove(hints[i]))
                            removedCount++;
                    }

                    if (assemblyCollection.Count == 0)
                        hintGroups.Remove(assemblyName);
                }

                if (removedCount > 0)
                    InvalidateCachesLocked();
            }

            if (removedCount > 0)
            {
                RaiseCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            }

            return removedCount;
        }

        internal AbstractHint[] ReplaceHints(string assemblyName, IReadOnlyList<AbstractHint> newHints)
        {
            AbstractHint[] removed;
            bool changed = false;

            lock (collectionLock)
            {
                if (hintGroups.TryGetValue(assemblyName, out List<AbstractHint> assemblyCollection))
                {
                    removed = assemblyCollection.Count == 0 ? Array.Empty<AbstractHint>() : assemblyCollection.ToArray();
                    if (removed.Length > 0)
                        changed = true;
                    assemblyCollection.Clear();
                }
                else
                {
                    removed = Array.Empty<AbstractHint>();
                    assemblyCollection = null!;
                }

                int newCount = newHints.Count;
                if (newCount > 0)
                {
                    if (assemblyCollection is null)
                    {
                        assemblyCollection = new List<AbstractHint>(Math.Max(4, newCount));
                        hintGroups.Add(assemblyName, assemblyCollection);
                    }

                    for (int i = 0; i < newCount; i++)
                        assemblyCollection.Add(newHints[i]);

                    changed = true;
                }
                else if (assemblyCollection is not null)
                {
                    hintGroups.Remove(assemblyName);
                }

                if (changed)
                    InvalidateCachesLocked();
            }

            if (changed)
            {
                RaiseCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            }

            return removed;
        }

        internal bool RemoveHint(string? assemblyName, AbstractHint hint)
        {
            bool success = false;

            lock (collectionLock)
            {
                if (assemblyName is null)
                {
                    List<string>? emptyKeys = null;
                    foreach (KeyValuePair<string, List<AbstractHint>> kvp in hintGroups)
                    {
                        if (kvp.Value.Remove(hint))
                        {
                            success = true;
                            if (kvp.Value.Count == 0)
                            {
                                emptyKeys ??= new List<string>(2);
                                emptyKeys.Add(kvp.Key);
                            }
                        }
                    }

                    if (emptyKeys is not null)
                    {
                        for (int i = 0; i < emptyKeys.Count; i++)
                            hintGroups.Remove(emptyKeys[i]);
                    }
                }
                else
                {
                    if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> assemblyCollection))
                        return false;

                    if (assemblyCollection.Remove(hint))
                    {
                        success = true;
                        if (assemblyCollection.Count == 0)
                            hintGroups.Remove(assemblyName);
                    }
                }

                if (success)
                    InvalidateCachesLocked();
            }

            if (success)
            {
                RaiseCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, hint));
            }

            return success;
        }

        internal AbstractHint? RemoveHintByGuid(string assemblyName, Guid guid)
        {
            AbstractHint? removed = null;

            lock (collectionLock)
            {
                if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> assemblyCollection))
                    return null;

                for (int i = 0; i < assemblyCollection.Count; i++)
                {
                    AbstractHint hint = assemblyCollection[i];
                    if (hint.Guid == guid)
                    {
                        assemblyCollection.RemoveAt(i);
                        removed = hint;
                        break;
                    }
                }

                if (removed is null)
                    return null;

                if (assemblyCollection.Count == 0)
                    hintGroups.Remove(assemblyName);

                InvalidateCachesLocked();
            }

            RaiseCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed));
            return removed;
        }

        internal List<AbstractHint>? RemoveHintsById(string assemblyName, string id)
        {
            List<AbstractHint>? removed = null;

            lock (collectionLock)
            {
                if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> assemblyCollection))
                    return null;

                int writeIdx = 0;
                int count = assemblyCollection.Count;
                for (int i = 0; i < count; i++)
                {
                    AbstractHint hint = assemblyCollection[i];
                    if (string.Equals(hint.Id, id, StringComparison.Ordinal))
                    {
                        removed ??= new List<AbstractHint>(4);
                        removed.Add(hint);
                    }
                    else
                    {
                        if (writeIdx != i)
                            assemblyCollection[writeIdx] = hint;
                        writeIdx++;
                    }
                }

                if (removed is null)
                    return null;

                if (writeIdx == 0)
                {
                    hintGroups.Remove(assemblyName);
                }
                else
                {
                    assemblyCollection.RemoveRange(writeIdx, count - writeIdx);
                }

                InvalidateCachesLocked();
            }

            for (int i = 0; i < removed.Count; i++)
            {
                RaiseCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed[i]));
            }

            return removed;
        }

        internal List<AbstractHint> RemoveHint(string? assemblyName, Func<AbstractHint, bool> predicate)
        {
            List<AbstractHint> updatedHints = [];

            lock (collectionLock)
            {
                if (assemblyName is null)
                {
                    List<string>? emptyKeys = null;
                    foreach (KeyValuePair<string, List<AbstractHint>> kvp in hintGroups)
                    {
                        List<AbstractHint> collection = kvp.Value;
                        int writeIdx = 0;
                        int count = collection.Count;

                        for (int i = 0; i < count; i++)
                        {
                            AbstractHint hint = collection[i];
                            if (predicate(hint))
                            {
                                updatedHints.Add(hint);
                            }
                            else
                            {
                                if (writeIdx != i)
                                    collection[writeIdx] = hint;
                                writeIdx++;
                            }
                        }

                        if (writeIdx < count)
                        {
                            if (writeIdx == 0)
                            {
                                emptyKeys ??= new List<string>(2);
                                emptyKeys.Add(kvp.Key);
                            }
                            else
                            {
                                collection.RemoveRange(writeIdx, count - writeIdx);
                            }
                        }
                    }

                    if (emptyKeys is not null)
                    {
                        for (int i = 0; i < emptyKeys.Count; i++)
                            hintGroups.Remove(emptyKeys[i]);
                    }
                }
                else
                {
                    if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> assemblyCollection))
                        return updatedHints;

                    int writeIdx = 0;
                    int count = assemblyCollection.Count;
                    for (int i = 0; i < count; i++)
                    {
                        AbstractHint hint = assemblyCollection[i];
                        if (predicate(hint))
                        {
                            updatedHints.Add(hint);
                        }
                        else
                        {
                            if (writeIdx != i)
                                assemblyCollection[writeIdx] = hint;
                            writeIdx++;
                        }
                    }

                    if (writeIdx < count)
                    {
                        if (writeIdx == 0)
                            hintGroups.Remove(assemblyName);
                        else
                            assemblyCollection.RemoveRange(writeIdx, count - writeIdx);
                    }
                }

                if (updatedHints.Count > 0)
                    InvalidateCachesLocked();
            }

            if (updatedHints.Count > 0)
            {
                for (int i = 0; i < updatedHints.Count; i++)
                {
                    RaiseCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, updatedHints[i]));
                }
            }

            return updatedHints;
        }

        internal void ClearHints(string? assemblyName)
        {
            ClearHintsAndReturnRemoved(assemblyName);
        }

        internal AbstractHint[] ClearHintsAndReturnRemoved(string? assemblyName)
        {
            AbstractHint[] removed;

            lock (collectionLock)
            {
                if (assemblyName is null)
                {
                    int total = 0;
                    foreach (List<AbstractHint> group in hintGroups.Values)
                        total += group.Count;

                    if (total == 0)
                    {
                        hintGroups.Clear();
                        removed = Array.Empty<AbstractHint>();
                    }
                    else
                    {
                        removed = new AbstractHint[total];
                        int offset = 0;
                        foreach (List<AbstractHint> group in hintGroups.Values)
                        {
                            if (group.Count > 0)
                            {
                                group.CopyTo(0, removed, offset, group.Count);
                                offset += group.Count;
                            }
                        }

                        hintGroups.Clear();
                    }
                }
                else
                {
                    if (!hintGroups.TryGetValue(assemblyName, out List<AbstractHint> assemblyCollection))
                        return Array.Empty<AbstractHint>();

                    removed = assemblyCollection.Count == 0 ? Array.Empty<AbstractHint>() : assemblyCollection.ToArray();
                    assemblyCollection.Clear();
                    hintGroups.Remove(assemblyName);
                }

                InvalidateCachesLocked();
            }

            RaiseCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            return removed;
        }

        private void InvalidateCachesLocked()
        {
            Volatile.Write(ref version, version + 1);
            Volatile.Write(ref allGroupsCache, null);
            Volatile.Write(ref allHintsCache, null);
        }

        private void RaiseCollectionChanged(NotifyCollectionChangedEventArgs argument)
        {
            CollectionChanged?.Invoke(this, argument);
        }
    }
}
