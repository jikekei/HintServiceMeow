namespace HintServiceMeow.Core.Models.Hints
{
    using System;
    using System.ComponentModel;
    using System.Runtime.CompilerServices;
    using System.Threading;
    using HintServiceMeow.Core.Enum;
    using HintServiceMeow.Core.Interface;
    using HintServiceMeow.Core.Models.Arguments;
    using HintServiceMeow.Core.Models.HintContent;
    using HintServiceMeow.Core.Utilities;
    using HintServiceMeow.Core.Utilities.Tools;

    /// <summary>
    /// Represents the base class for all hints displayed on a player's screen.
    /// Provides common properties such as text content, font size, sync speed, and visibility.
    /// </summary>
    public abstract class AbstractHint : INotifyPropertyChanged
    {
        private static readonly PropertyChangedEventArgs SyncSpeedChangedArgs = new(nameof(SyncSpeed));
        private static readonly PropertyChangedEventArgs FontSizeChangedArgs = new(nameof(FontSize));
        private static readonly PropertyChangedEventArgs LineHeightChangedArgs = new(nameof(LineHeight));
        private static readonly PropertyChangedEventArgs ContentChangedArgs = new(nameof(Content));
        private static readonly PropertyChangedEventArgs TextChangedArgs = new(nameof(Text));
        private static readonly PropertyChangedEventArgs AutoTextChangedArgs = new(nameof(AutoText));
        private static readonly PropertyChangedEventArgs HideChangedArgs = new(nameof(Hide));
        private static readonly PropertyChangedEventArgs YCoordinateChangedArgs = new(nameof(Hint.YCoordinate));
        private static readonly PropertyChangedEventArgs XCoordinateChangedArgs = new(nameof(Hint.XCoordinate));
        private static readonly PropertyChangedEventArgs AlignmentChangedArgs = new(nameof(Hint.Alignment));
        private static readonly PropertyChangedEventArgs YCoordinateAlignChangedArgs = new(nameof(Hint.YCoordinateAlign));
        private static readonly PropertyChangedEventArgs TopBoundaryChangedArgs = new(nameof(DynamicHint.TopBoundary));
        private static readonly PropertyChangedEventArgs BottomBoundaryChangedArgs = new(nameof(DynamicHint.BottomBoundary));
        private static readonly PropertyChangedEventArgs LeftBoundaryChangedArgs = new(nameof(DynamicHint.LeftBoundary));
        private static readonly PropertyChangedEventArgs RightBoundaryChangedArgs = new(nameof(DynamicHint.RightBoundary));
        private static readonly PropertyChangedEventArgs TargetYChangedArgs = new(nameof(DynamicHint.TargetY));
        private static readonly PropertyChangedEventArgs TargetXChangedArgs = new(nameof(DynamicHint.TargetX));
        private static readonly PropertyChangedEventArgs TopMarginChangedArgs = new(nameof(DynamicHint.TopMargin));
        private static readonly PropertyChangedEventArgs BottomMarginChangedArgs = new(nameof(DynamicHint.BottomMargin));
        private static readonly PropertyChangedEventArgs LeftMarginChangedArgs = new(nameof(DynamicHint.LeftMargin));
        private static readonly PropertyChangedEventArgs RightMarginChangedArgs = new(nameof(DynamicHint.RightMargin));
        private static readonly PropertyChangedEventArgs PriorityChangedArgs = new(nameof(DynamicHint.Priority));
        private static readonly PropertyChangedEventArgs StrategyChangedArgs = new(nameof(DynamicHint.Strategy));

        private readonly Guid guid = Guid.NewGuid();
        private readonly object contentLock = new();

        private ReaderWriterLockSlim? lockObj;
        private IUpdateAnalyser? analyser;

        private string id = string.Empty;

        private int syncSpeed = (int)HintSyncSpeed.Normal;

        private int fontSize = 20;

        private float lineHeight;

        private AbstractHintContent content = new StringContent(string.Empty);

        private int hide;
        private long stateVersion;

        #region Constructors

        /// <summary>
        /// Initializes a new instance of the <see cref="AbstractHint"/> class with default values.
        /// </summary>
        protected AbstractHint()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="AbstractHint"/> class by copying properties from an existing hint.
        /// </summary>
        /// <param name="hint">The hint whose properties are copied into this instance.</param>
        protected AbstractHint(AbstractHint hint)
        {
            id = Volatile.Read(ref hint.id);
            syncSpeed = Volatile.Read(ref hint.syncSpeed);
            fontSize = Volatile.Read(ref hint.fontSize);
            lineHeight = Volatile.Read(ref hint.lineHeight);
            content = Volatile.Read(ref hint.content);
            hide = Volatile.Read(ref hint.hide);
        }
        #endregion

        #region Events

        /// <summary>
        /// Occurs when a property value changes.
        /// </summary>
        public event PropertyChangedEventHandler? PropertyChanged;

        #endregion

        #region Properties

        /// <summary>
        /// Gets or sets the update analyser used to track and estimate hint update timing.
        /// </summary>
        public IUpdateAnalyser UpdateAnalyser
        {
            get => Volatile.Read(ref analyser) ?? LazyInitializer.EnsureInitialized(ref analyser, static () => new UpdateAnalyzer())!;

            set => Volatile.Write(ref analyser, value);
        }

        /// <summary>
        /// Gets the unique identifier for this hint instance.
        /// </summary>
        public Guid Guid => guid;

        /// <summary>
        /// Gets or sets the logical identifier used to group or retrieve this hint.
        /// </summary>
        public string Id
        {
            get => Volatile.Read(ref id);

            set => Volatile.Write(ref id, value);
        }

        /// <summary>
        /// Gets or sets the synchronization speed that controls how quickly this hint's updates are sent to the display.
        /// </summary>
        public HintSyncSpeed SyncSpeed
        {
            get => (HintSyncSpeed)Volatile.Read(ref syncSpeed);

            set
            {
                int newVal = (int)value;
                if (Interlocked.Exchange(ref syncSpeed, newVal) == newVal)
                    return;

                OnHintUpdated(nameof(SyncSpeed));
            }
        }

        /// <summary>
        /// Gets or sets the font size of the hint text.
        /// </summary>
        public int FontSize
        {
            get => Volatile.Read(ref fontSize);

            set
            {
                if (Interlocked.Exchange(ref fontSize, value) == value)
                    return;

                OnHintUpdated(nameof(FontSize));
            }
        }

        /// <summary>
        /// Gets or sets the line height multiplier for the hint text.
        /// </summary>
        public float LineHeight
        {
            get => Volatile.Read(ref lineHeight);

            set
            {
                float prev = Interlocked.Exchange(ref lineHeight, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(LineHeight));
            }
        }

        /// <summary>
        /// Gets or sets the content displayed by this hint.
        /// </summary>
        public AbstractHintContent Content
        {
            get => Volatile.Read(ref content);

            set
            {
                lock (contentLock)
                {
                    if (ReferenceEquals(content, value))
                        return;

                    content.ContentUpdated -= OnContentUpdate;

                    content = value;
                    content.ContentUpdated += OnContentUpdate;
                }

                OnHintUpdated(nameof(Content));
            }
        }

        /// <summary>
        /// Gets or sets the plain text of this hint when the content is a <see cref="StringContent"/>.
        /// Returns <see langword="null"/> if the current content is not a <see cref="StringContent"/>.
        /// </summary>
        public string? Text
        {
            get
            {
                AbstractHintContent current = Volatile.Read(ref content);
                if (current is StringContent)
                    return current.GetText();

                return null;
            }

            set
            {
                StringContent? existingStringContent = null;
                bool replaced = false;

                try
                {
                    lock (contentLock)
                    {
                        if (content is StringContent textContent)
                        {
                            existingStringContent = textContent;
                        }
                        else
                        {
                            content.ContentUpdated -= OnContentUpdate;
                            content = new StringContent(value);
                            content.ContentUpdated += OnContentUpdate;
                            replaced = true;
                        }
                    }

                    if (existingStringContent is not null)
                    {
                        if (string.Equals(existingStringContent.Text, value, StringComparison.Ordinal))
                            return;

                        existingStringContent.Text = value;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Instance.Error(ex);
                }

                if (replaced || existingStringContent is not null)
                {
                    OnHintUpdated(nameof(Text));
                }
            }
        }

        /// <summary>
        /// Gets or sets the auto-text handler used to dynamically generate hint content.
        /// Setting this property replaces the current content with an <see cref="AutoContent"/> instance.
        /// Returns <see langword="null"/> if the current content is not an <see cref="AutoContent"/>.
        /// </summary>
        public AutoContent.TextUpdateHandler? AutoText
        {
            get
            {
                if (Volatile.Read(ref content) is AutoContent autoContent)
                    return autoContent.AutoText;

                return null;
            }

            set
            {
                lock (contentLock)
                {
                    content.ContentUpdated -= OnContentUpdate;
                    content = new AutoContent(value);
                    content.ContentUpdated += OnContentUpdate;
                }

                OnHintUpdated(nameof(AutoText));
            }
        }

        /// <summary>
        /// Gets or sets a value indicating whether this hint is hidden from the player's display.
        /// </summary>
        public bool Hide
        {
            get => Volatile.Read(ref hide) != 0;

            set
            {
                int newVal = value ? 1 : 0;
                if (Interlocked.Exchange(ref hide, newVal) == newVal)
                    return;

                OnHintUpdated(nameof(Hide));
            }
        }

        /// <summary>
        /// Gets the monotonically increasing state version incremented on every property or content mutation.
        /// </summary>
        internal long StateVersion => Volatile.Read(ref stateVersion);

        /// <summary>
        /// Gets the reader/writer lock used to synchronize access to this hint's fields.
        /// </summary>
        protected ReaderWriterLockSlim Lock =>
            Volatile.Read(ref lockObj)
            ?? LazyInitializer.EnsureInitialized(ref lockObj, static () => new ReaderWriterLockSlim(LockRecursionPolicy.SupportsRecursion))!;
        #endregion

        #region Methods

        /// <summary>
        /// Attempts to update the hint content in response to an update-available event.
        /// </summary>
        /// <param name="ev">The event arguments containing the player display context.</param>
        public virtual void TryUpdateHint(UpdateAvailableEventArg ev)
        {
            AbstractHintContent current = Volatile.Read(ref content);

            // Fast path: static StringContent has a no-op TryUpdate; skip ContentUpdateArg allocation
            if (current.GetType() == typeof(StringContent))
                return;

            // Fast path: skip ContentUpdateArg allocation when AutoContent is not yet due
            if (current is AutoContent autoContent && !autoContent.IsDueNow())
                return;

            current.TryUpdate(new ContentUpdateArg(this, ev.PlayerDisplay));
        }

        /// <summary>
        /// Estimates next update without eagerly allocating an UpdateAnalyzer for static hints that never changed.
        /// </summary>
        /// <returns>Estimated next update time, or <see cref="DateTime.MaxValue"/> if unavailable.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal DateTime TryEstimateNextUpdate()
        {
            IUpdateAnalyser? currentAnalyser = Volatile.Read(ref analyser);
            return currentAnalyser is null ? DateTime.MaxValue : currentAnalyser.EstimateNextUpdate();
        }

        /// <summary>
        /// Returns whether this hint currently has a content type requiring per-tick update polling.
        /// </summary>
        /// <returns><see langword="true"/> if content is not plain <see cref="StringContent"/>.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool NeedsContentTickUpdate()
        {
            AbstractHintContent? current = Volatile.Read(ref content);
            return current is not null && current.GetType() != typeof(StringContent);
        }

        /// <summary>
        /// Not thread friendly, should only be used in pool.
        /// </summary>
        /// <param name="copyFrom">Copy parameter from.</param>
        internal void CopyFieldsFrom(AbstractHint copyFrom)
        {
            this.id = Volatile.Read(ref copyFrom.id);
            this.syncSpeed = Volatile.Read(ref copyFrom.syncSpeed);
            this.fontSize = Volatile.Read(ref copyFrom.fontSize);
            this.lineHeight = Volatile.Read(ref copyFrom.lineHeight);
            this.content = Volatile.Read(ref copyFrom.content);
            this.hide = Volatile.Read(ref copyFrom.hide);
            Interlocked.Increment(ref stateVersion);
        }

        /// <summary>
        /// Not thread friendly, should only be used in pool.
        /// </summary>
        internal virtual void ResetFields()
        {
            this.id = string.Empty;
            this.content = null!;
            Interlocked.Increment(ref stateVersion);
        }

        /// <summary>
        /// Raises the <see cref="PropertyChanged"/> event and notifies the update analyser of a change.
        /// </summary>
        /// <param name="argumentName">The name of the property that changed.</param>
        protected virtual void OnHintUpdated(string argumentName)
        {
            Interlocked.Increment(ref stateVersion);

            PropertyChangedEventHandler? handler = PropertyChanged;
            IUpdateAnalyser? currentAnalyser = Volatile.Read(ref analyser);

            if (currentAnalyser is not null)
            {
                currentAnalyser.OnUpdate();
            }
            else if (handler is not null)
            {
                // Lazily initialize analyser only when hint is actively attached/observed
                UpdateAnalyser.OnUpdate();
            }

            handler?.Invoke(this, GetCachedPropertyChangedArgs(argumentName));
        }

        private static PropertyChangedEventArgs GetCachedPropertyChangedArgs(string propertyName)
        {
            return propertyName switch
            {
                nameof(Text) => TextChangedArgs,
                nameof(Content) => ContentChangedArgs,
                nameof(Hide) => HideChangedArgs,
                nameof(FontSize) => FontSizeChangedArgs,
                nameof(LineHeight) => LineHeightChangedArgs,
                nameof(SyncSpeed) => SyncSpeedChangedArgs,
                nameof(AutoText) => AutoTextChangedArgs,
                nameof(Hint.YCoordinate) => YCoordinateChangedArgs,
                nameof(Hint.XCoordinate) => XCoordinateChangedArgs,
                nameof(Hint.Alignment) => AlignmentChangedArgs,
                nameof(Hint.YCoordinateAlign) => YCoordinateAlignChangedArgs,
                nameof(DynamicHint.TopBoundary) => TopBoundaryChangedArgs,
                nameof(DynamicHint.BottomBoundary) => BottomBoundaryChangedArgs,
                nameof(DynamicHint.LeftBoundary) => LeftBoundaryChangedArgs,
                nameof(DynamicHint.RightBoundary) => RightBoundaryChangedArgs,
                nameof(DynamicHint.TargetY) => TargetYChangedArgs,
                nameof(DynamicHint.TargetX) => TargetXChangedArgs,
                nameof(DynamicHint.TopMargin) => TopMarginChangedArgs,
                nameof(DynamicHint.BottomMargin) => BottomMarginChangedArgs,
                nameof(DynamicHint.LeftMargin) => LeftMarginChangedArgs,
                nameof(DynamicHint.RightMargin) => RightMarginChangedArgs,
                nameof(DynamicHint.Priority) => PriorityChangedArgs,
                nameof(DynamicHint.Strategy) => StrategyChangedArgs,
                _ => new PropertyChangedEventArgs(propertyName),
            };
        }

        private void OnContentUpdate()
        {
            OnHintUpdated(nameof(Content));
        }
        #endregion
    }
}
