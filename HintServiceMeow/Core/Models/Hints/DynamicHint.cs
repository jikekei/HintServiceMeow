namespace HintServiceMeow.Core.Models.Hints
{
    using System.Threading;
    using HintServiceMeow.Core.Enum;

    /// <summary>
    /// Represents a hint that dynamically positions itself within defined boundaries on the player's screen,
    /// avoiding overlap with other hints.
    /// </summary>
    public class DynamicHint : AbstractHint
    {
        private float topBoundary = 0f;
        private float bottomBoundary = 1000f;

        private float leftBoundary = -1200f;
        private float rightBoundary = 1200f;

        private float targetY = 700f;
        private float targetX = 0f;

        private float topMargin = 5f;
        private float bottomMargin = 5f;
        private float leftMargin = 100f;
        private float rightMargin = 100f;

        private int priority = (int)HintPriority.Medium;
        private int strategy = (int)DynamicHintStrategy.Hide;

        #region Constructors

        /// <summary>
        /// Initializes a new instance of the <see cref="DynamicHint"/> class with default values.
        /// </summary>
        public DynamicHint()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="DynamicHint"/> class by copying properties from an existing dynamic hint.
        /// </summary>
        /// <param name="hint">The dynamic hint whose properties are copied into this instance.</param>
        public DynamicHint(DynamicHint hint)
            : base(hint)
        {
            topBoundary = Volatile.Read(ref hint.topBoundary);
            bottomBoundary = Volatile.Read(ref hint.bottomBoundary);

            leftBoundary = Volatile.Read(ref hint.leftBoundary);
            rightBoundary = Volatile.Read(ref hint.rightBoundary);

            targetY = Volatile.Read(ref hint.targetY);
            targetX = Volatile.Read(ref hint.targetX);

            topMargin = Volatile.Read(ref hint.topMargin);
            bottomMargin = Volatile.Read(ref hint.bottomMargin);
            leftMargin = Volatile.Read(ref hint.leftMargin);
            rightMargin = Volatile.Read(ref hint.rightMargin);

            priority = Volatile.Read(ref hint.priority);
            strategy = Volatile.Read(ref hint.strategy);
        }

        #endregion

        /// <summary>
        /// Gets or sets the top boundary of the dynamic hint.
        /// </summary>
        public float TopBoundary
        {
            get => Volatile.Read(ref topBoundary);

            set
            {
                float prev = Interlocked.Exchange(ref topBoundary, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(TopBoundary));
            }
        }

        /// <summary>
        /// Gets or sets the bottom boundary of the dynamic hint.
        /// </summary>
        public float BottomBoundary
        {
            get => Volatile.Read(ref bottomBoundary);

            set
            {
                float prev = Interlocked.Exchange(ref bottomBoundary, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(BottomBoundary));
            }
        }

        /// <summary>
        /// Gets or sets the left boundary of the dynamic hint. Should be more than -1200.
        /// </summary>
        public float LeftBoundary
        {
            get => Volatile.Read(ref leftBoundary);

            set
            {
                float prev = Interlocked.Exchange(ref leftBoundary, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(LeftBoundary));
            }
        }

        /// <summary>
        /// Gets or sets the right boundary of the dynamic hint. Should be less than 1200.
        /// </summary>
        public float RightBoundary
        {
            get => Volatile.Read(ref rightBoundary);

            set
            {
                float prev = Interlocked.Exchange(ref rightBoundary, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(RightBoundary));
            }
        }

        /// <summary>
        /// Gets or sets the Y coordinate that dynamic hint will try to reach.
        /// </summary>
        public float TargetY
        {
            get => Volatile.Read(ref targetY);

            set
            {
                float prev = Interlocked.Exchange(ref targetY, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(TargetY));
            }
        }

        /// <summary>
        /// Gets or sets the X coordinate that dynamic hint will try to reach.
        /// </summary>
        public float TargetX
        {
            get => Volatile.Read(ref targetX);

            set
            {
                float prev = Interlocked.Exchange(ref targetX, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(TargetX));
            }
        }

        /// <summary>
        /// Gets or sets the top margin in pixels between this hint and any hint placed above it.
        /// </summary>
        public float TopMargin
        {
            get => Volatile.Read(ref topMargin);

            set
            {
                float prev = Interlocked.Exchange(ref topMargin, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(TopMargin));
            }
        }

        /// <summary>
        /// Gets or sets the bottom margin in pixels between this hint and any hint placed below it.
        /// </summary>
        public float BottomMargin
        {
            get => Volatile.Read(ref bottomMargin);

            set
            {
                float prev = Interlocked.Exchange(ref bottomMargin, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(BottomMargin));
            }
        }

        /// <summary>
        /// Gets or sets the left margin in pixels applied when this hint is positioned horizontally.
        /// </summary>
        public float LeftMargin
        {
            get => Volatile.Read(ref leftMargin);

            set
            {
                float prev = Interlocked.Exchange(ref leftMargin, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(LeftMargin));
            }
        }

        /// <summary>
        /// Gets or sets the right margin in pixels applied when this hint is positioned horizontally.
        /// </summary>
        public float RightMargin
        {
            get => Volatile.Read(ref rightMargin);

            set
            {
                float prev = Interlocked.Exchange(ref rightMargin, value);
                if (prev.Equals(value))
                    return;

                OnHintUpdated(nameof(RightMargin));
            }
        }

        /// <summary>
        /// Gets or sets the priority of the hint, higher priority means the hint is less likely to be covered by other hint.
        /// </summary>
        public HintPriority Priority
        {
            get => (HintPriority)Volatile.Read(ref priority);

            set
            {
                int newVal = (int)value;
                if (Interlocked.Exchange(ref priority, newVal) == newVal)
                    return;

                OnHintUpdated(nameof(Priority));
            }
        }

        /// <summary>
        /// Gets or sets the fallback strategy used when no valid display position is available.
        /// </summary>
        public DynamicHintStrategy Strategy
        {
            get => (DynamicHintStrategy)Volatile.Read(ref strategy);

            set
            {
                int newVal = (int)value;
                if (Interlocked.Exchange(ref strategy, newVal) == newVal)
                    return;

                OnHintUpdated(nameof(Strategy));
            }
        }
    }
}
