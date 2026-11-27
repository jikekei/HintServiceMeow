namespace HintServiceMeow.Core.Utilities
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Threading.Tasks;
    using HintServiceMeow.Core.Enum;
    using HintServiceMeow.Core.Interface;
    using HintServiceMeow.Core.Models.Arguments;
    using HintServiceMeow.Core.Models.Hints;
    using HintServiceMeow.Core.Models.Parser;
    using HintServiceMeow.Core.Utilities.Parser;
    using HintServiceMeow.Core.Utilities.Pools;
    using HintServiceMeow.Core.Utilities.Tools;
    using HintServiceMeow.Core.Utilities.UnityAdaptors;
    using HintServiceMeow.Plugin;

    /// <summary>
    /// Adapt raw unity rich text into HSM.
    /// Uses a lock-free read cache and monotonic per-group versioning to prevent out-of-order
    /// concurrent async completions from overwriting newer hints or resurrecting cleared hints.
    /// </summary>
    internal class CompatibilityAdaptor : ICompatibilityAdaptor, IDestructible
    {
        private static readonly ConcurrentDictionary<string, byte> RegisteredAssembliesMap = new();
        private static readonly ConcurrentReadCache<string, IReadOnlyList<Hint>> HintCache = new(500, StringComparer.Ordinal);

        private readonly object stateLock = new();
        private readonly Dictionary<string, GroupState> groupStates = new();
        private readonly PlayerDisplay playerDisplay; // Initialize in constructor
        private readonly IPool<RichTextParser> richTextParserPool; // Initialize in constructor
        private readonly ICoroutineRunner coroutineRunner; // Initialize in constructor

        private volatile bool destructed; // To prevent multiple destruct calls

        internal CompatibilityAdaptor(
            PlayerDisplay playerDisplay,
            IPool<RichTextParser>? richTextParserPool = null,
            ICoroutineRunner? coroutineRunner = null)
        {
            this.playerDisplay = playerDisplay ?? throw new ArgumentNullException(nameof(playerDisplay));
            this.richTextParserPool = richTextParserPool ?? RichTextParserPool.Instance;
            this.coroutineRunner = coroutineRunner ?? new UnityCoroutineRunner();
        }

        internal static ICollection<string> RegisteredAssemblies => RegisteredAssembliesMap.Keys;

        void IDestructible.Destruct()
        {
            if (destructed)
                return;

            destructed = true; // Mark as destructed

            lock (stateLock)
            {
                foreach (GroupState state in groupStates.Values)
                {
                    state.Version++;
                    state.RemoveHandle?.Kill(); // Stop all running coroutines
                    state.RemoveHandle = null;
                }

                groupStates.Clear(); // Clear the dictionary
            }
        }

        public void ShowHint(CompatibilityAdaptorArg ev)
        {
            if (ev is null)
                throw new ArgumentNullException(nameof(ev));

            string assemblyName = ev.AssemblyName;
            string content = ev.Content ?? string.Empty;
            float duration = Math.Min(ev.Duration, float.MaxValue - 1f);

            // Record the assembly that is using the compatibility adaptor (thread-safe)
            RegisteredAssembliesMap.TryAdd(assemblyName, 0);

            if (IsAssemblyDisabled(assemblyName) // Config limitation
                || content.Length > ushort.MaxValue) // Length limitation
                return;

            // Use internal assembly name to ensure safety
            string internalAssemblyName = "CompatibilityAdaptor-" + assemblyName;

            if (destructed) // If the adaptor has been destructed, do not proceed
                return;

            // For negative duration or empty content, invalidate any in-flight async parse and clear hint
            if (duration <= 0f || string.IsNullOrEmpty(content))
            {
                lock (stateLock)
                {
                    if (destructed)
                        return;

                    if (groupStates.TryGetValue(internalAssemblyName, out GroupState existing))
                    {
                        existing.Version++;
                        existing.RemoveHandle?.Kill();
                        existing.RemoveHandle = null;
                    }
                    else
                    {
                        groupStates[internalAssemblyName] = new GroupState { Version = 1 };
                    }
                }

                playerDisplay.InternalClearHint(internalAssemblyName);
                playerDisplay.ForceUpdate();
                return;
            }

            long requestVersion;

            // Clear hint after duration + 0.1 seconds
            lock (stateLock)
            {
                if (destructed)
                    return;

                if (!groupStates.TryGetValue(internalAssemblyName, out GroupState state))
                {
                    state = new GroupState();
                    groupStates[internalAssemblyName] = state;
                }

                state.RemoveHandle?.Kill(); // Stop the previous coroutine if exists
                requestVersion = ++state.Version;

                // Capture exact requestVersion so an older timer never clears a newer hint
                long capturedVersion = requestVersion;
                state.RemoveHandle = coroutineRunner.CallAfter(TimeSpan.FromSeconds(duration + 0.1f), () =>
                {
                    bool shouldClear = false;
                    lock (stateLock)
                    {
                        if (!destructed
                            && groupStates.TryGetValue(internalAssemblyName, out GroupState current)
                            && current.Version == capturedVersion)
                        {
                            current.RemoveHandle = null;
                            shouldClear = true;
                        }
                    }

                    if (shouldClear)
                    {
                        playerDisplay.InternalClearHint(internalAssemblyName);
                        playerDisplay.ForceUpdate();
                    }
                });
            }

            DateTime expireTime = DateTime.Now.AddSeconds(Math.Min(duration, 5f)); // Wait for at most 5 second and at least the duration

            // Start new show action with monotonic version guard
            _ = InternalShowHint(internalAssemblyName, content, expireTime, requestVersion);
        }

        private static bool IsAssemblyDisabled(string assemblyName)
        {
            List<string>? disabled = Plugin.Instance?.Config?.DisabledCompatAdapter;
            if (disabled is null)
                return false;

            for (int i = 0; i < disabled.Count; i++)
            {
                if (string.Equals(disabled[i], assemblyName, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private async Task InternalShowHint(string internalAssemblyName, string content, DateTime expireTime, long requestVersion)
        {
            try
            {
                if (destructed)
                    return;

                // Check if the hint is already cached (lock-free read)
                if (HintCache.TryGet(content, out IReadOnlyList<Hint> cachedHintList))
                {
                    ReplaceHintIfCurrent(internalAssemblyName, cachedHintList, requestVersion);
                    return;
                }

                // Parse the content to hints off the caller thread
                IReadOnlyList<Hint> hintList = await ConcurrentTaskDispatcher.Instance
                    .Enqueue(() => Task.FromResult(ParseRichTextToHints(content)))
                    .ConfigureAwait(false);

                // Add result to cache
                HintCache.Add(content, hintList);

                // Update only if adaptor is alive, content is not expired, and no newer ShowHint superseded this request
                if (!destructed && DateTime.Now < expireTime)
                {
                    ReplaceHintIfCurrent(internalAssemblyName, hintList, requestVersion);
                }
            }
            catch (Exception ex)
            {
                // Make sure to clear hint only if this request is still the active version
                if (!destructed && IsVersionCurrent(internalAssemblyName, requestVersion))
                    playerDisplay.InternalClearHint(internalAssemblyName);
                Logger.Instance.Error($"Error while generating hint for {internalAssemblyName}: {ex}");
            }
        }

        private bool IsVersionCurrent(string internalAssemblyName, long requestVersion)
        {
            lock (stateLock)
            {
                return !destructed
                    && groupStates.TryGetValue(internalAssemblyName, out GroupState state)
                    && state.Version == requestVersion;
            }
        }

        private void ReplaceHintIfCurrent(string assemblyName, IReadOnlyList<Hint> hints, long requestVersion)
        {
            if (!IsVersionCurrent(assemblyName, requestVersion))
                return;

            playerDisplay.InternalReplaceHints(assemblyName, hints);
            playerDisplay.ForceUpdate(); // Since all the CompatibilityAdaptor hint is not synced, we need to force update
        }

        private IReadOnlyList<Hint> ParseRichTextToHints(string content)
        {
            RichTextParser parser = richTextParserPool.Rent();
            IReadOnlyList<LineInfo> lineInfoList;
            try
            {
                lineInfoList = parser.ParseTextReadOnly(content, 40);
            }
            finally
            {
                richTextParserPool.Return(parser);
            }

            int lineCount = lineInfoList.Count;
            if (lineCount == 0)
                return Array.Empty<Hint>();

            float totalHeight = 0f;
            for (int i = 0; i < lineCount; i++)
                totalHeight += lineInfoList[i].Height;

            float accumulatedHeight = 0f;
            List<Hint> result = new(lineCount);

            for (int i = 0; i < lineCount; i++)
            {
                LineInfo lineInfo = lineInfoList[i];

                // If not empty line, then add hint
                if (!string.IsNullOrWhiteSpace(lineInfo.RawText) && lineInfo.Characters.Count > 0)
                {
                    result.Add(new Hint
                    {
                        Text = lineInfo.RawText,
                        XCoordinate = lineInfo.Pos,
                        YCoordinate = 700f - (totalHeight * 0.5f) + lineInfo.Height + accumulatedHeight,
                        YCoordinateAlign = HintVerticalAlign.Bottom,
                        Alignment = lineInfo.Alignment,
                        FontSize = (int)lineInfo.Characters[0].FontSize,
                        SyncSpeed = HintSyncSpeed.UnSync, // To make sure that when the compatibility adaptor is clearing the previous hint, the player display will not be updated
                    });
                }

                accumulatedHeight += lineInfo.Height;
            }

            return result.ToArray();
        }

        private sealed class GroupState
        {
            public ICoroutine? RemoveHandle { get; set; }

            public long Version { get; set; }
        }
    }
}
