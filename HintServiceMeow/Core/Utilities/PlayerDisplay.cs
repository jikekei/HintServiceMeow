namespace HintServiceMeow.Core.Utilities
{
    using System;
    using System.Collections.Concurrent;
    using System.Collections.Generic;
    using System.Collections.Specialized;
    using System.ComponentModel;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using HintServiceMeow.Core.Enum;
    using HintServiceMeow.Core.Extension;
    using HintServiceMeow.Core.Interface;
    using HintServiceMeow.Core.Models;
    using HintServiceMeow.Core.Models.Arguments;
    using HintServiceMeow.Core.Models.Hints;
    using HintServiceMeow.Core.Utilities.Parser;
    using HintServiceMeow.Core.Utilities.Tools;
    using HintServiceMeow.Core.Utilities.UnityAdaptors;

    /// <summary>
    /// Represents a player's display, responsible for managing hints and rendering them on the player's screen.
    /// </summary>
    public class PlayerDisplay : IPlayerDisplay, IDestructible
    {
        private static readonly TimeSpan PeriodicRefreshInterval = TimeSpan.FromSeconds(5);
        private static readonly long PeriodicRefreshTicks = GlobalScheduleEngine.TimeSpanToStopwatchTicks(PeriodicRefreshInterval);
        private static readonly long ErrorBackoffTicks = GlobalScheduleEngine.SecondsToStopwatchTicks(1.0);
        private static readonly ConcurrentDictionary<Assembly, string> AssemblyNameCache = new();
        private static readonly ConcurrentDictionary<Type, bool> HintTypeOverridesTryUpdateCache = new();

        private readonly List<IDisplayOutput> displayOutputs = [];
        private readonly object displayOutputsLock = new();

        private readonly List<AbstractHint> tickUpdateHints = [];
        private readonly object tickUpdateHintsLock = new();

        private readonly IPlayerContext playerContext; // Initialize in constructor
        private readonly HintCollection hintCollection = new();
        private readonly ITaskScheduler updateScheduler; // Initialize in constructor
        private readonly TaskScheduler? concreteUpdateScheduler;
        private readonly bool usesSharedTicker;

        private readonly Action parseWorkAction;
        private readonly Action dispatchSendAction;
        private readonly UpdateAvailableEventArg cachedUpdateArg;

        private volatile IDisplayOutput[] displayOutputsSnapshot = Array.Empty<IDisplayOutput>();
        private volatile AbstractHint[] tickUpdateHintsSnapshot = Array.Empty<AbstractHint>();

        private IHintParser hintParser = new HintParser();
        private ICompatibilityAdaptor adapter; // Initialize in constructor

        private IMainThreadDispatcher mainThreadDispatcher = new UnityMainThreadDispatcher();

        private ICoroutine? coroutine;
        private ICoroutineRunner? coroutineRunner;

        private int isParsing;
        private string? pendingRichText;
        private long errorBackoffUntilTimestamp;
        private volatile bool isDestructed;

        internal PlayerDisplay(
            IPlayerContext playerContext,
            HintCollection? displayHints = null,
            ITaskScheduler? updateScheduler = null,
            ICompatibilityAdaptor? adaptor = null,
            IHintParser? hintParser = null,
            IEnumerable<IDisplayOutput>? displayOutputs = null,
            IMainThreadDispatcher? dispatcher = null,
            ICoroutineRunner? coroutineRunner = null)
        {
            // Initialize each components
            this.playerContext = playerContext ?? throw new ArgumentNullException(nameof(playerContext));

            if (displayHints != null)
                this.hintCollection = displayHints;
            if (hintParser != null)
                this.hintParser = hintParser;
            if (displayOutputs != null)
            {
                this.displayOutputs = new List<IDisplayOutput>(displayOutputs);
                this.displayOutputsSnapshot = this.displayOutputs.Count == 0 ? Array.Empty<IDisplayOutput>() : this.displayOutputs.ToArray();
            }

            if (dispatcher != null)
                this.mainThreadDispatcher = dispatcher;

            cachedUpdateArg = new UpdateAvailableEventArg(this);
            parseWorkAction = ExecuteParseWork;
            dispatchSendAction = ExecuteMainThreadSend;

            adapter = adaptor ?? new CompatibilityAdaptor(this); // Default compatibility adaptor
            this.updateScheduler = updateScheduler ?? new TaskScheduler(); // Default task scheduler with zero interval
            this.concreteUpdateScheduler = this.updateScheduler as TaskScheduler;

            // When collection changed, update the content on player's screen
            this.hintCollection.CollectionChanged += OnCollectionChanged;

            // Initialize update scheduler. Make update scheduler wait for a cycle when the previous parser is still running.
            this.updateScheduler.InvokeUntilSuccess = true;
            this.updateScheduler.Start(TimeSpan.Zero, OnSchedulerTick);

            // Production uses a single shared MEC coroutine across all PlayerDisplays; injected runners (tests) run per-instance
            if (coroutineRunner != null)
            {
                this.coroutineRunner = coroutineRunner;
                this.coroutine = this.coroutineRunner.StartCoroutine(CoroutineMethod());
            }
            else
            {
                this.usesSharedTicker = true;
                PlayerDisplayTickManager.Register(this);
            }
        }

        private PlayerDisplay(ReferenceHub referenceHub)
            : this(new ReferenceHubContext(referenceHub))
        {
            if (referenceHub is null)
                throw new ArgumentNullException(nameof(referenceHub));

            // Do not add display output for host
            if (referenceHub.IsHost)
                return;

            AddDisplayOutput(new ScpslDisplayOutput(referenceHub.connectionToClient));
        }

        /// <summary>
        /// Represents a method that handles the <see cref="UpdateAvailable"/> event.
        /// </summary>
        /// <param name="ev">The event arguments containing the player display context.</param>
        public delegate void UpdateAvailableEventHandler(UpdateAvailableEventArg ev);

        /// <summary>
        /// Invoked every tick when the player's display is ready to receive a hint update.
        /// </summary>
        public event UpdateAvailableEventHandler? UpdateAvailable;

        /// <summary>
        /// Gets the player this instance binds to.
        /// </summary>
        public ReferenceHub? ReferenceHub => playerContext is ReferenceHubContext context ? context.ReferenceHub : throw new NullReferenceException();

        /// <summary>
        /// Gets or sets the parser used to convert hint collections into display messages.
        /// </summary>
        /// <exception cref="ArgumentNullException">Thrown when the assigned value is <see langword="null"/>.</exception>
        public IHintParser HintParser
        {
            get => Volatile.Read(ref hintParser);
            set => Volatile.Write(ref hintParser, value ?? throw new ArgumentNullException(nameof(value)));
        }

        /// <summary>
        /// Gets or sets the compatibility adaptor used to send hints to the player.
        /// </summary>
        /// <exception cref="ArgumentNullException">Thrown when the assigned value is <see langword="null"/>.</exception>
        public ICompatibilityAdaptor CompatibilityAdaptor
        {
            get => Volatile.Read(ref adapter);
            set => Volatile.Write(ref adapter, value ?? throw new ArgumentNullException(nameof(value)));
        }

        internal bool IsDestructed => isDestructed;

        /// <summary>
        /// Gets or creates the <see cref="PlayerDisplay"/> instance for the specified reference hub.
        /// </summary>
        /// <param name="referenceHub">The <see cref="global::ReferenceHub"/> that owns the <see cref="PlayerDisplay"/>.</param>
        /// <returns>The <see cref="PlayerDisplay"/> assigned to the given <see cref="global::ReferenceHub"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="referenceHub"/> is <see langword="null"/>.</exception>
        public static PlayerDisplay Get(ReferenceHub referenceHub)
        {
            if (referenceHub is null)
                throw new ArgumentNullException(nameof(referenceHub));

            if (ReferenceHubRegistry.Map.TryGetValue(referenceHub, out PlayerDisplay? existing))
                return existing;

            return ReferenceHubRegistry.Map.GetOrAdd(referenceHub, static hub => new PlayerDisplay(hub));
        }

        /// <summary>
        /// Gets or creates the <see cref="PlayerDisplay"/> instance for the specified LabApi player.
        /// </summary>
        /// <param name="player">The LabApi player whose display is retrieved or created.</param>
        /// <returns>The <see cref="PlayerDisplay"/> assigned to the given player.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="player"/> is <see langword="null"/>.</exception>
        public static PlayerDisplay Get(LabApi.Features.Wrappers.Player player)
        {
            if (player is null)
                throw new ArgumentNullException(nameof(player));

            return Get(player.ReferenceHub);
        }

#if EXILED
        /// <summary>
        /// Get the PlayerDisplay instance of the player. If the instance have not been created yet, then it will create one.
        /// Not Thread Safe.
        /// </summary>
        /// <param name="player">The owner of the <see cref="PlayerDisplay"/>.</param>
        /// <returns>The players <see cref="PlayerDisplay"/>.</returns>
        public static PlayerDisplay Get(Exiled.API.Features.Player player)
        {
            if (player is null)
                throw new ArgumentNullException(nameof(player));

            return Get(player.ReferenceHub);
        }
#endif

        /// <summary>
        /// Forces an immediate display update. Only needed when using <see cref="HintSyncSpeed.UnSync"/>.
        /// </summary>
        /// <param name="useFastUpdate">If <see langword="true"/>, schedules the update as soon as possible; otherwise applies a short delay.</param>
        public void ForceUpdate(bool useFastUpdate = false)
        {
            ScheduleUpdate(useFastUpdate ? 0f : 0.3f);
        }

        /// <summary>
        /// Sets the minimum interval between each updates.
        /// </summary>
        /// <remarks>Use this method to control how frequently updates are allowed to occur. Setting a
        /// longer interval can help reduce resource usage by limiting update frequency.</remarks>
        /// <param name="interval">The minimum time interval that must elapse between updates. Must be a positive value.</param>
        public void SetMinUpdateInterval(TimeSpan interval)
        {
            updateScheduler.MinInterval = interval;
        }

        /// <summary>
        /// Registers an additional display output target that will receive rendered hint content.
        /// </summary>
        /// <param name="output">The display output to add.</param>
        public void AddDisplayOutput(IDisplayOutput output)
        {
            lock (displayOutputsLock)
            {
                displayOutputs.Add(output);
                displayOutputsSnapshot = displayOutputs.ToArray();
            }
        }

        /// <summary>
        /// Removes the specified display output target.
        /// </summary>
        /// <param name="output">The display output to remove.</param>
        public void RemoveDisplayOutput(IDisplayOutput output)
        {
            lock (displayOutputsLock)
            {
                if (displayOutputs.Remove(output))
                    displayOutputsSnapshot = displayOutputs.Count == 0 ? Array.Empty<IDisplayOutput>() : displayOutputs.ToArray();
            }
        }

        /// <summary>
        /// Removes all display output targets of the specified type.
        /// </summary>
        /// <typeparam name="T">The type of display output to remove.</typeparam>
        public void RemoveDisplayOutput<T>()
            where T : IDisplayOutput
        {
            lock (displayOutputsLock)
            {
                if (displayOutputs.RemoveAll(static x => x is T) > 0)
                    displayOutputsSnapshot = displayOutputs.Count == 0 ? Array.Empty<IDisplayOutput>() : displayOutputs.ToArray();
            }
        }

        /// <summary>
        /// Adds a hint to this player's display under the calling assembly's group.
        /// </summary>
        /// <param name="hint">The hint to add. Ignored if <see langword="null"/>.</param>
        public void AddHint(AbstractHint? hint)
        {
            if (hint is null)
                return;

            InternalAddHint(GetCachedAssemblyName(Assembly.GetCallingAssembly()), hint);
        }

        /// <summary>
        /// Adds a collection of hints to this player's display under the calling assembly's group.
        /// </summary>
        /// <param name="hints">The hints to add. Ignored if <see langword="null"/>.</param>
        public void AddHint(IEnumerable<AbstractHint>? hints)
        {
            if (hints is null)
                return;

            string groupName = GetCachedAssemblyName(Assembly.GetCallingAssembly());
            InternalAddHints(groupName, hints);
        }

        /// <summary>
        /// Adds one or more hints to this player's display under the calling assembly's group.
        /// </summary>
        /// <param name="hints">The hints to add. Ignored if <see langword="null"/> or empty.</param>
        public void AddHint(params AbstractHint[]? hints)
        {
            if (hints is null || hints.Length == 0)
                return;

            string groupName = GetCachedAssemblyName(Assembly.GetCallingAssembly());
            if (hints.Length == 1)
            {
                if (hints[0] is not null)
                    InternalAddHint(groupName, hints[0]);
                return;
            }

            InternalAddHints(groupName, hints);
        }

        /// <summary>
        /// Only use this if you know what you are doing. Add a hint to a specified group.
        /// </summary>
        /// <param name="hint">Hint added.</param>
        /// <param name="groupName">Group the hint will be assigned to.</param>
        public void AddHint(AbstractHint? hint, string groupName)
        {
            if (hint is null)
                return;

            InternalAddHint(groupName, hint);
        }

        /// <summary>
        /// Adds a hint to the player's display and schedules its removal or hiding after the specified duration.
        /// </summary>
        /// <param name="hint">The hint to show.</param>
        /// <param name="duration">The duration in seconds before the after-show action is applied.</param>
        /// <param name="afterShow">The action to take after the duration elapses.</param>
        public void ShowHint(AbstractHint hint, float duration = 7f, AfterShowAction afterShow = AfterShowAction.Remove)
        {
            if (hint is null)
                return;

            string groupName = GetCachedAssemblyName(Assembly.GetCallingAssembly());

            this.InternalAddHint(groupName, hint);

            switch (afterShow)
            {
                case AfterShowAction.Remove:
                    this.RemoveAfter(hint, duration);
                    break;
                case AfterShowAction.Hide:
                    hint.HideAfter(duration);
                    break;
            }
        }

        /// <summary>
        /// Adds a collection of hints to the player's display and schedules their removal or hiding after the specified duration.
        /// </summary>
        /// <param name="hints">The hints to show.</param>
        /// <param name="duration">The duration in seconds before the after-show action is applied.</param>
        /// <param name="afterShow">The action to take after the duration elapses.</param>
        public void ShowHint(IEnumerable<AbstractHint> hints, float duration = 7f, AfterShowAction afterShow = AfterShowAction.Remove)
        {
            if (hints is null)
                return;

            string groupName = GetCachedAssemblyName(Assembly.GetCallingAssembly());

            foreach (AbstractHint hint in hints)
            {
                this.InternalAddHint(groupName, hint);

                switch (afterShow)
                {
                    case AfterShowAction.Remove:
                        this.RemoveAfter(hint, duration);
                        break;
                    case AfterShowAction.Hide:
                        hint.HideAfter(duration);
                        break;
                }
            }
        }

        /// <summary>
        /// Removes the specified hint from the calling assembly's group.
        /// </summary>
        /// <param name="hint">The hint to remove. Ignored if <see langword="null"/>.</param>
        public void RemoveHint(AbstractHint? hint)
        {
            if (hint is null)
                return;

            InternalRemoveHint(GetCachedAssemblyName(Assembly.GetCallingAssembly()), hint);
        }

        /// <summary>
        /// Removes a collection of hints from the calling assembly's group.
        /// </summary>
        /// <param name="hints">The hints to remove. Ignored if <see langword="null"/>.</param>
        public void RemoveHint(IEnumerable<AbstractHint>? hints)
        {
            if (hints is null)
                return;

            string groupName = GetCachedAssemblyName(Assembly.GetCallingAssembly());
            InternalRemoveHints(groupName, hints);
        }

        /// <summary>
        /// Removes one or more hints from the calling assembly's group.
        /// </summary>
        /// <param name="hints">The hints to remove. Ignored if <see langword="null"/> or empty.</param>
        public void RemoveHint(params AbstractHint[]? hints)
        {
            if (hints is null || hints.Length == 0)
                return;

            string groupName = GetCachedAssemblyName(Assembly.GetCallingAssembly());
            if (hints.Length == 1)
            {
                if (hints[0] is not null)
                    InternalRemoveHint(groupName, hints[0]);
                return;
            }

            InternalRemoveHints(groupName, hints);
        }

        /// <summary>
        /// Removes the specified hint from the given group.
        /// </summary>
        /// <param name="hint">The hint to remove. Ignored if <see langword="null"/>.</param>
        /// <param name="groupName">The group name to remove the hint from.</param>
        public void RemoveHint(AbstractHint? hint, string groupName)
        {
            if (hint is null)
                return;

            InternalRemoveHint(groupName, hint);
        }

        /// <summary>
        /// Removes all hints with the specified identifier from the calling assembly's group.
        /// </summary>
        /// <param name="id">The identifier of the hints to remove.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="id"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is an empty string.</exception>
        public void RemoveHint(string id)
        {
            if (id is null)
                throw new ArgumentNullException(nameof(id));

            if (id.Length == 0)
                throw new ArgumentException("A empty string had been passed to RemoveHint");

            InternalRemoveHint(GetCachedAssemblyName(Assembly.GetCallingAssembly()), id);
        }

        /// <summary>
        /// Removes the hint with the specified <see cref="Guid"/> from the calling assembly's group.
        /// </summary>
        /// <param name="id">The unique identifier of the hint to remove.</param>
        public void RemoveHint(Guid id)
        {
            InternalRemoveHint(GetCachedAssemblyName(Assembly.GetCallingAssembly()), id);
        }

        /// <summary>
        /// Removes all hints registered by the calling assembly.
        /// </summary>
        public void ClearHint()
        {
            InternalClearHint(GetCachedAssemblyName(Assembly.GetCallingAssembly()));
        }

        /// <summary>
        /// Returns the first hint registered by the calling assembly that matches the specified identifier.
        /// </summary>
        /// <param name="id">The identifier to search for.</param>
        /// <returns>The matching <see cref="AbstractHint"/>, or <see langword="null"/> if none is found.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="id"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is an empty string.</exception>
        public AbstractHint? GetHint(string? id)
        {
            if (id is null)
                throw new ArgumentNullException(nameof(id));

            if (id.Length == 0)
                throw new ArgumentException("A empty string had been passed to GetHint");

            return hintCollection.FindFirstById(GetCachedAssemblyName(Assembly.GetCallingAssembly()), id);
        }

        /// <summary>
        /// Returns the first hint registered by the calling assembly that matches the specified <see cref="Guid"/>.
        /// </summary>
        /// <param name="guid">The unique identifier to search for.</param>
        /// <returns>The matching <see cref="AbstractHint"/>, or <see langword="null"/> if none is found.</returns>
        public AbstractHint? GetHint(Guid guid)
            => hintCollection.FindFirstByGuid(GetCachedAssemblyName(Assembly.GetCallingAssembly()), guid);

        /// <summary>
        /// Returns all hints registered by the calling assembly that match the specified identifier.
        /// </summary>
        /// <param name="id">The identifier to filter hints by.</param>
        /// <returns>An enumerable sequence of matching hints.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="id"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is an empty string.</exception>
        public IEnumerable<AbstractHint> GetHints(string id)
        {
            if (id is null)
                throw new ArgumentNullException(nameof(id));

            if (id.Length == 0)
                throw new ArgumentException("A empty string had been passed to GetHints");

            return hintCollection.GetHintsById(GetCachedAssemblyName(Assembly.GetCallingAssembly()), id);
        }

        /// <summary>
        /// Returns all hints registered by the calling assembly.
        /// </summary>
        /// <returns>An enumerable sequence of all hints belonging to the calling assembly.</returns>
        public IEnumerable<AbstractHint> GetHints()
        {
            return InternalGetHints(GetCachedAssemblyName(Assembly.GetCallingAssembly()));
        }

        /// <summary>
        /// Determines whether any hint registered by the calling assembly has the specified identifier.
        /// </summary>
        /// <param name="id">The identifier to search for.</param>
        /// <returns><see langword="true"/> if a matching hint exists; otherwise <see langword="false"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="id"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is an empty string.</exception>
        public bool HasHint(string id)
        {
            if (id is null)
                throw new ArgumentNullException(nameof(id));

            if (id.Length == 0)
                throw new ArgumentException("A empty string had been passed to HasHint");

            return hintCollection.FindFirstById(GetCachedAssemblyName(Assembly.GetCallingAssembly()), id) is not null;
        }

        /// <summary>
        /// Determines whether any hint registered by the calling assembly matches the specified <see cref="Guid"/>.
        /// </summary>
        /// <param name="guid">The unique identifier to search for.</param>
        /// <returns><see langword="true"/> if a matching hint exists; otherwise <see langword="false"/>.</returns>
        public bool HasHint(Guid guid)
        {
            return hintCollection.FindFirstByGuid(GetCachedAssemblyName(Assembly.GetCallingAssembly()), guid) is not null;
        }

        /// <summary>
        /// Attempts to retrieve the first hint registered by the calling assembly that matches the specified identifier.
        /// </summary>
        /// <param name="id">The identifier to search for.</param>
        /// <param name="hint">When this method returns, contains the matching hint, or <see langword="null"/> if none was found.</param>
        /// <returns><see langword="true"/> if a matching hint was found; otherwise <see langword="false"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="id"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is an empty string.</exception>
#nullable disable
        public bool TryGetHint(string id, out AbstractHint hint)
        {
            if (id is null)
                throw new ArgumentNullException(nameof(id));

            if (id.Length == 0)
                throw new ArgumentException("A empty string had been passed to TryGetHint");

            hint = hintCollection.FindFirstById(GetCachedAssemblyName(Assembly.GetCallingAssembly()), id);
            return hint != null;
        }

        /// <summary>
        /// Attempts to retrieve the first hint registered by the calling assembly that matches the specified <see cref="Guid"/>.
        /// </summary>
        /// <param name="guid">The unique identifier to search for.</param>
        /// <param name="hint">When this method returns, contains the matching hint, or <see langword="null"/> if none was found.</param>
        /// <returns><see langword="true"/> if a matching hint was found; otherwise <see langword="false"/>.</returns>
        public bool TryGetHint(Guid guid, out AbstractHint hint)
        {
            hint = hintCollection.FindFirstByGuid(GetCachedAssemblyName(Assembly.GetCallingAssembly()), guid);
            return hint != null;
        }
#nullable restore

        /// <summary>
        /// Attempts to retrieve all hints registered by the calling assembly that match the specified identifier.
        /// </summary>
        /// <param name="id">The identifier to search for.</param>
        /// <param name="hints">When this method returns, contains the matching hints.</param>
        /// <returns><see langword="true"/> if at least one matching hint was found; otherwise <see langword="false"/>.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="id"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="id"/> is an empty string.</exception>
        public bool TryGetHints(string? id, out IEnumerable<AbstractHint> hints)
        {
            if (id is null)
                throw new ArgumentNullException(nameof(id));

            if (id.Length == 0)
                throw new ArgumentException("A empty string had been passed to TryGetHints");

            IReadOnlyList<AbstractHint> matched = hintCollection.GetHintsById(GetCachedAssemblyName(Assembly.GetCallingAssembly()), id);
            hints = matched;
            return matched.Count > 0;
        }

        void IDestructible.Destruct()
        {
            isDestructed = true; // Mark as destroyed to prevent further actions

            if (usesSharedTicker)
                PlayerDisplayTickManager.Unregister(this);
            else
                coroutine?.Kill(); // Stop coroutine

            // Clear collection's reference to this pd
            hintCollection.CollectionChanged -= OnCollectionChanged;

            // Clear hint's reference to this pd and clear collection atomically
            AbstractHint[] allRemoved = hintCollection.ClearHintsAndReturnRemoved(null);
            for (int i = 0; i < allRemoved.Length; i++)
            {
                allRemoved[i].PropertyChanged -= OnHintUpdate;
            }

            lock (tickUpdateHintsLock)
            {
                tickUpdateHints.Clear();
                tickUpdateHintsSnapshot = Array.Empty<AbstractHint>();
            }

            UpdateAvailable = null; // Clear external subscribers

            ((IDestructible)updateScheduler).Destruct(); // Stop task scheduler
            ((IDestructible)adapter).Destruct(); // Stop compatibility adaptor's coroutines
        }

        internal static void Destruct(ReferenceHub referenceHub)
        {
            if (referenceHub is null)
                throw new ArgumentNullException(nameof(referenceHub));

            if (ReferenceHubRegistry.Map.TryRemove(referenceHub, out PlayerDisplay? pd))
            {
                ((IDestructible)pd).Destruct();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static string GetCachedAssemblyName(Assembly assembly)
        {
            return AssemblyNameCache.GetOrAdd(assembly, static asm => asm.FullName);
        }

        internal void InternalAddHint(string name, AbstractHint hint)
        {
            hint.PropertyChanged += OnHintUpdate;

            if (RequiresTickUpdate(hint))
            {
                RegisterTickUpdateHint(hint);
            }

            hintCollection.AddHint(name, hint);
        }

        internal void InternalAddHints(string name, IEnumerable<AbstractHint> hints)
        {
            List<AbstractHint> batch = hints is ICollection<AbstractHint> col ? new List<AbstractHint>(col.Count) : new List<AbstractHint>(4);
            foreach (AbstractHint hint in hints)
            {
                if (hint is null)
                    continue;

                hint.PropertyChanged += OnHintUpdate;
                if (RequiresTickUpdate(hint))
                    RegisterTickUpdateHint(hint);

                batch.Add(hint);
            }

            if (batch.Count == 1)
                hintCollection.AddHint(name, batch[0]);
            else if (batch.Count > 1)
                hintCollection.AddHints(name, batch);
        }

        internal void InternalRemoveHint(string? name, AbstractHint hint)
        {
            hint.PropertyChanged -= OnHintUpdate;
            UnregisterTickUpdateHint(hint);

            hintCollection.RemoveHint(name, hint);
        }

        internal void InternalRemoveHints(string? name, IEnumerable<AbstractHint> hints)
        {
            List<AbstractHint> batch = hints is ICollection<AbstractHint> col ? new List<AbstractHint>(col.Count) : new List<AbstractHint>(4);
            foreach (AbstractHint hint in hints)
            {
                if (hint is null)
                    continue;

                hint.PropertyChanged -= OnHintUpdate;
                UnregisterTickUpdateHint(hint);
                batch.Add(hint);
            }

            if (batch.Count == 1)
                hintCollection.RemoveHint(name, batch[0]);
            else if (batch.Count > 1)
                hintCollection.RemoveHints(name, batch);
        }

        internal void InternalReplaceHints(string name, IReadOnlyList<AbstractHint> newHints)
        {
            for (int i = 0; i < newHints.Count; i++)
            {
                AbstractHint hint = newHints[i];
                hint.PropertyChanged += OnHintUpdate;
                if (RequiresTickUpdate(hint))
                    RegisterTickUpdateHint(hint);
            }

            AbstractHint[] removed = hintCollection.ReplaceHints(name, newHints);
            for (int i = 0; i < removed.Length; i++)
            {
                AbstractHint oldHint = removed[i];
                oldHint.PropertyChanged -= OnHintUpdate;
                UnregisterTickUpdateHint(oldHint);
            }
        }

        internal void InternalRemoveHint(string name, Guid guid)
        {
            AbstractHint? removed = hintCollection.RemoveHintByGuid(name, guid);
            if (removed is null)
                return;

            removed.PropertyChanged -= OnHintUpdate;
            UnregisterTickUpdateHint(removed);
        }

        internal void InternalRemoveHint(string name, string id)
        {
            List<AbstractHint>? removed = hintCollection.RemoveHintsById(name, id);
            if (removed is null)
                return;

            for (int i = 0; i < removed.Count; i++)
            {
                AbstractHint hint = removed[i];
                hint.PropertyChanged -= OnHintUpdate;
                UnregisterTickUpdateHint(hint);
            }
        }

        internal void InternalClearHint(string name)
        {
            AbstractHint[] removed = hintCollection.ClearHintsAndReturnRemoved(name);
            for (int i = 0; i < removed.Length; i++)
            {
                AbstractHint hint = removed[i];
                hint.PropertyChanged -= OnHintUpdate;
                UnregisterTickUpdateHint(hint);
            }
        }

        internal IReadOnlyList<AbstractHint> InternalGetHints(string name)
        {
            return hintCollection.GetHints(name);
        }

        internal IReadOnlyList<AbstractHint> InternalGetHints(string name, Func<AbstractHint, bool> predicate)
        {
            return hintCollection.GetHints(name, predicate);
        }

        internal void ShowCompatibilityHint(string assemblyName, string? content, float duration) => adapter.ShowHint(new CompatibilityAdaptorArg(assemblyName, content, duration));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool RequiresTickUpdate(AbstractHint hint)
        {
            if (hint.NeedsContentTickUpdate())
                return true;

            Type type = hint.GetType();
            if (type == typeof(Hint) || type == typeof(DynamicHint))
                return false;

            return HintTypeOverridesTryUpdateCache.GetOrAdd(type, static t =>
            {
                MethodInfo? method = t.GetMethod(nameof(AbstractHint.TryUpdateHint), BindingFlags.Public | BindingFlags.Instance);
                return method is not null && method.DeclaringType != typeof(AbstractHint);
            });
        }

        private void RegisterTickUpdateHint(AbstractHint hint)
        {
            lock (tickUpdateHintsLock)
            {
                if (!tickUpdateHints.Contains(hint))
                {
                    tickUpdateHints.Add(hint);
                    tickUpdateHintsSnapshot = tickUpdateHints.ToArray();
                }
            }
        }

        private void UnregisterTickUpdateHint(AbstractHint hint)
        {
            if (tickUpdateHintsSnapshot.Length == 0)
                return;

            lock (tickUpdateHintsLock)
            {
                if (tickUpdateHints.Remove(hint))
                {
                    tickUpdateHintsSnapshot = tickUpdateHints.Count == 0 ? Array.Empty<AbstractHint>() : tickUpdateHints.ToArray();
                }
            }
        }

        private bool OnSchedulerTick()
        {
            if (isDestructed)
                return true;

            if (Interlocked.CompareExchange(ref isParsing, 1, 0) != 0)
                return false; // If a parser task is already running, wait till next cycle to update

            updateScheduler.Pause(); // Pause action until the parser task is finishing
            ConcurrentTaskDispatcher.EnqueueGlobalAction(parseWorkAction);

            return true;
        }

        private void ExecuteParseWork()
        {
            if (isDestructed)
            {
                Volatile.Write(ref isParsing, 0);
                return;
            }

            try
            {
                string richText = Volatile.Read(ref hintParser).ParseToMessage(hintCollection);

                if (isDestructed)
                {
                    Volatile.Write(ref isParsing, 0);
                    return;
                }

                Volatile.Write(ref pendingRichText, richText);
                mainThreadDispatcher.Dispatch(dispatchSendAction);
            }
            catch (Exception ex)
            {
                Logger.Instance.Error(ex);
                Volatile.Write(ref isParsing, 0);
                updateScheduler.Resume(); // Resume action if parser or main thread dispatcher failed
            }
        }

        private void ExecuteMainThreadSend()
        {
            try
            {
                if (isDestructed)
                    return;

                string? richText = Interlocked.Exchange(ref pendingRichText, null);
                if (richText is not null)
                    SendHint(richText);
            }
            catch (Exception ex)
            {
                Logger.Instance.Error(ex);
            }
            finally
            {
                Volatile.Write(ref isParsing, 0);
                updateScheduler.Resume(); // Resume action after the parser task is finishing
            }
        }

        private IEnumerator<float> CoroutineMethod()
        {
            while (true)
            {
                yield return -1f;

                // If player has quit, then stop the coroutine
                if (!playerContext.IsValid())
                    break;

                // Reset the success flag
                bool isSuccessful = ExecuteTickCore(GlobalScheduleEngine.GetTimestamp());

                // If the update is not successful, wait for a while before trying again so that it will not stuck the log.
                if (!isSuccessful)
                {
                    yield return 1f;
                }
            }
        }

        private bool TickFromSharedManager(long nowTimestamp)
        {
            if (nowTimestamp < errorBackoffUntilTimestamp)
                return true;

            if (!playerContext.IsValid())
                return false;

            if (!ExecuteTickCore(nowTimestamp))
                errorBackoffUntilTimestamp = nowTimestamp + ErrorBackoffTicks;

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool ExecuteTickCore(long nowTimestamp)
        {
            try
            {
                bool needsPeriodicRefresh;
                bool isReady;

                if (concreteUpdateScheduler is not null)
                {
                    // Lock-free single-timestamp check (zero TaskScheduler locks per frame)
                    concreteUpdateScheduler.CheckTickState(nowTimestamp, PeriodicRefreshTicks, out needsPeriodicRefresh, out isReady);
                }
                else
                {
                    needsPeriodicRefresh = updateScheduler.Elapsed > PeriodicRefreshInterval;
                    isReady = false;
                }

                // Periodic update
                if (needsPeriodicRefresh)
                    ScheduleUpdate();

                UpdateAvailableEventHandler? externalHandler = UpdateAvailable;
                AbstractHint[] autoHints = tickUpdateHintsSnapshot;

                if (externalHandler is not null || autoHints.Length > 0)
                {
                    bool ready = concreteUpdateScheduler is not null ? isReady : updateScheduler.IsReadyForNextAction;
                    if (ready)
                    {
                        cachedUpdateArg.PlayerDisplay = this;

                        for (int i = 0; i < autoHints.Length; i++)
                        {
                            autoHints[i].TryUpdateHint(cachedUpdateArg);
                        }

                        externalHandler?.Invoke(cachedUpdateArg);
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Instance.Error(ex);
                return false;
            }
        }

        private void OnCollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            ScheduleUpdate();
        }

        private void OnHintUpdate(object sender, PropertyChangedEventArgs ev)
        {
            if (sender is not AbstractHint hint)
                return;

            // Keep tick-update tracking synchronized when hint content changes between StringContent and AutoContent/custom
            if (ev.PropertyName == nameof(AbstractHint.Content) || ev.PropertyName == nameof(AbstractHint.AutoText))
            {
                if (RequiresTickUpdate(hint))
                    RegisterTickUpdateHint(hint);
                else
                    UnregisterTickUpdateHint(hint);
            }

            // Skip if the hint's property changed when it is hidden
            if (ev.PropertyName != nameof(AbstractHint.Hide) && hint.Hide)
                return;

            HintSyncSpeed speed = hint.SyncSpeed;
            if (speed == HintSyncSpeed.UnSync)
                return;

            float maxWaitingTime = speed switch
            {
                HintSyncSpeed.Fastest => 0f,
                HintSyncSpeed.Fast => 0.1f,
                HintSyncSpeed.Normal => 0.3f,
                HintSyncSpeed.Slow => 1f,
                HintSyncSpeed.Slowest => 3f,
                _ => throw new ArgumentOutOfRangeException(),
            };

            ScheduleUpdate(maxWaitingTime, hint);
        }

        private void ScheduleUpdate(float maxWaitingTime = float.MinValue, AbstractHint? updatingHint = null)
        {
            if (maxWaitingTime <= 0f)
            {
                updateScheduler.Invoke();
                return;
            }

            bool debug = Logger.IsDebugEnabled;
            if (debug)
                Logger.Instance.Debug($"Scheduling update with max waiting time: {maxWaitingTime}s");

            IReadOnlyList<AbstractHint> allHints = hintCollection.AllHints;
            int hintCount = allHints.Count;

            if (debug)
                Logger.Instance.Debug($"Predicting hints count: {hintCount}");

            DateTime now = DateTime.Now;
            DateTime maxTime = now.AddSeconds(maxWaitingTime);
            DateTime delayedUpdateTime = now;

            if (debug)
                Logger.Instance.Debug($"delayed update: {delayedUpdateTime}");

            HintSyncSpeed? updatingSpeed = updatingHint?.SyncSpeed;

            for (int i = 0; i < hintCount; i++)
            {
                AbstractHint h = allHints[i];
                if (ReferenceEquals(h, updatingHint))
                    continue;

                if (updatingSpeed.HasValue && h.SyncSpeed < updatingSpeed.Value)
                    continue;

                if (debug)
                    Logger.Instance.Debug($"Predicting hint: {h.Id} ({h.Guid})");

                DateTime estNextUpdate = h.TryEstimateNextUpdate();

                if (estNextUpdate == DateTime.MaxValue)
                    continue;

                if (debug)
                {
                    TimeSpan delta = estNextUpdate - now;
                    Logger.Instance.Debug($"Estimated next update time: {estNextUpdate} (in {delta.TotalSeconds}s)");
                }

                // Only consider the updates that will happen within the max waiting time
                if (estNextUpdate > delayedUpdateTime && estNextUpdate < maxTime)
                    delayedUpdateTime = estNextUpdate;
            }

            if (debug)
                Logger.Instance.Debug($"Final delayed update: {delayedUpdateTime}");

            float delay = (float)(delayedUpdateTime - now).TotalSeconds;

            // Clamp delay to maxWaitingTime
            // Increase delay by 10% to increase hit rate of prediction
            delay = Math.Min(maxWaitingTime, delay * 1.1f);

            updateScheduler.Invoke(delay, DelayType.KeepFastest);
        }

        private void SendHint(string text)
        {
            IDisplayOutput[] outputsSnapshot = displayOutputsSnapshot;
            if (outputsSnapshot.Length == 0)
                return;

            DisplayOutputArg arg = new(this, text);
            for (int i = 0; i < outputsSnapshot.Length; i++)
            {
                try
                {
                    outputsSnapshot[i].ShowHint(arg);
                }
                catch (Exception ex)
                {
                    Logger.Instance.Error(ex);
                }
            }
        }

        private static class ReferenceHubRegistry
        {
            public static readonly ConcurrentDictionary<ReferenceHub, PlayerDisplay> Map = new();
        }

        /// <summary>
        /// Consolidates all production PlayerDisplay per-frame checks into a single shared MEC coroutine,
        /// reducing 200+ Unity/MEC coroutine state machines down to 1 coroutine and 1 timestamp read per frame.
        /// </summary>
        private static class PlayerDisplayTickManager
        {
            private static readonly object SyncLock = new();
            private static readonly List<PlayerDisplay> ActiveDisplays = new(64);

            private static volatile PlayerDisplay[] snapshot = Array.Empty<PlayerDisplay>();
            private static ICoroutineRunner? sharedRunner;
            private static ICoroutine? sharedCoroutine;

            public static void Register(PlayerDisplay display)
            {
                lock (SyncLock)
                {
                    if (!ActiveDisplays.Contains(display))
                    {
                        ActiveDisplays.Add(display);
                        snapshot = ActiveDisplays.ToArray();
                    }

                    if (sharedCoroutine is null)
                    {
                        sharedRunner ??= new UnityCoroutineRunner();
                        sharedCoroutine = sharedRunner.StartCoroutine(SharedTickLoop());
                    }
                }
            }

            public static void Unregister(PlayerDisplay display)
            {
                ICoroutine? coroutineToKill = null;

                lock (SyncLock)
                {
                    if (ActiveDisplays.Remove(display))
                    {
                        snapshot = ActiveDisplays.Count == 0 ? Array.Empty<PlayerDisplay>() : ActiveDisplays.ToArray();
                    }

                    if (ActiveDisplays.Count == 0 && sharedCoroutine is not null)
                    {
                        coroutineToKill = sharedCoroutine;
                        sharedCoroutine = null;
                    }
                }

                coroutineToKill?.Kill();
            }

            private static IEnumerator<float> SharedTickLoop()
            {
                while (true)
                {
                    yield return -1f;

                    PlayerDisplay[] current = snapshot;
                    if (current.Length == 0)
                    {
                        lock (SyncLock)
                        {
                            if (ActiveDisplays.Count == 0)
                            {
                                sharedCoroutine = null;
                                yield break;
                            }
                        }

                        continue;
                    }

                    long now = GlobalScheduleEngine.GetTimestamp();
                    for (int i = 0; i < current.Length; i++)
                    {
                        PlayerDisplay pd = current[i];
                        if (pd.isDestructed)
                            continue;

                        if (!pd.TickFromSharedManager(now))
                        {
                            Unregister(pd);
                        }
                    }
                }
            }
        }
    }
}
