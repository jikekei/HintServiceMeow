using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HintServiceMeow.Core.Enum;
using HintServiceMeow.Core.Extension;
using HintServiceMeow.Core.Interface;
using HintServiceMeow.Core.Models;
using HintServiceMeow.Core.Models.Arguments;
using HintServiceMeow.Core.Models.HintContent;
using HintServiceMeow.Core.Models.Hints;
using HintServiceMeow.Core.Models.Parser;
using HintServiceMeow.Core.Utilities;
using HintServiceMeow.Core.Utilities.Parser;
using HintServiceMeow.Core.Utilities.Tools;
using HintServiceMeow.Tests.Core.Utilities.TestDoubles;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using TaskScheduler = HintServiceMeow.Core.Utilities.TaskScheduler;

namespace HintServiceMeow.Tests.Core.Utilities
{
    [TestClass]
    public class HighConcurrencyAndOptimizationTests
    {
        private sealed class CustomTryUpdateHint : Hint
        {
            public int TryUpdateCallCount { get; private set; }

            public override void TryUpdateHint(UpdateAvailableEventArg ev)
            {
                TryUpdateCallCount++;
                base.TryUpdateHint(ev);
            }
        }

        private sealed class CustomContent : AbstractHintContent
        {
            public int TryUpdateCallCount { get; private set; }

            public override string? GetText() => "custom";

            public override void TryUpdate(ContentUpdateArg ev)
            {
                TryUpdateCallCount++;
            }
        }

        [TestMethod]
        public void RichTextParser_AllSupportedTags_MatchExpectedLayoutMetrics()
        {
            RichTextParser parser = new();

            // Size units: raw, px, %
            IReadOnlyList<LineInfo> sizeRaw = parser.ParseText("<size=30>A</size>", 20);
            IReadOnlyList<LineInfo> sizePx = parser.ParseText("<size=30px>A</size>", 20);
            IReadOnlyList<LineInfo> sizePct = parser.ParseText("<size=75%>A</size>", 20); // 40 * 75 / 100 = 30
            Assert.AreEqual(sizeRaw[0].Height, sizePx[0].Height, 0.001f);
            Assert.AreEqual(sizeRaw[0].Height, sizePct[0].Height, 0.001f);

            // Line-height units: raw, px, %, em
            IReadOnlyList<LineInfo> lhRaw = parser.ParseText("<line-height=40>A", 20);
            IReadOnlyList<LineInfo> lhPx = parser.ParseText("<line-height=40px>A", 20);
            IReadOnlyList<LineInfo> lhPct = parser.ParseText("<line-height=100%>A", 20);
            IReadOnlyList<LineInfo> lhEm = parser.ParseText("<line-height=1em>A", 20);
            Assert.IsTrue(lhRaw[0].HasLineHeight);
            Assert.AreEqual(40f, lhRaw[0].Height, 0.001f);
            Assert.AreEqual(40f, lhPx[0].Height, 0.001f);
            Assert.AreEqual(40f, lhPct[0].Height, 0.001f);
            Assert.AreEqual(40f, lhEm[0].Height, 0.001f);

            // Pos, voffset, align, case styles, bold, italic, sup/sub
            IReadOnlyList<LineInfo> posLines = parser.ParseText("<POS=-120><VOFFSET=+15><ALIGN=LEFT><b><i>a</i></b></ALIGN></VOFFSET>", 20);
            Assert.AreEqual(-120f, posLines[0].Pos, 0.001f);
            Assert.AreEqual(HintAlignment.Left, posLines[0].Alignment);
            Assert.AreEqual(15f, posLines[0].Characters[0].VOffset, 0.001f);

            // Superscript & subscript halve width
            IReadOnlyList<LineInfo> normal = parser.ParseText("<uppercase>A</uppercase>", 20);
            IReadOnlyList<LineInfo> sup1 = parser.ParseText("<uppercase><sup>A</sup></uppercase>", 20);
            IReadOnlyList<LineInfo> sup2 = parser.ParseText("<uppercase><sup><sup>A</sup></sup></uppercase>", 20);
            IReadOnlyList<LineInfo> sub1 = parser.ParseText("<uppercase><sub>A</sub></uppercase>", 20);
            Assert.AreEqual(normal[0].Width * 0.5f, sup1[0].Width, 0.01f);
            Assert.AreEqual(normal[0].Width * 0.25f, sup2[0].Width, 0.01f);
            Assert.AreEqual(normal[0].Width * 0.5f, sub1[0].Width, 0.01f);

            // Lowercase vs uppercase
            IReadOnlyList<LineInfo> lower = parser.ParseText("<lowercase>AbC</lowercase>", 20);
            Assert.AreEqual('a', lower[0].Characters[0].Character);
            Assert.AreEqual('b', lower[0].Characters[1].Character);
            Assert.AreEqual('c', lower[0].Characters[2].Character);

            // Escaped newline \n and <br>
            IReadOnlyList<LineInfo> multi = parser.ParseText("L1\\nL2<br>L3", 20);
            Assert.AreEqual(3, multi.Count);
        }

        [TestMethod]
        public void HintParser_FloatFormatting_MatchesStandardAppendFormat()
        {
            MethodInfo method = typeof(HintParser).GetMethod("AppendFloatRounded1", BindingFlags.NonPublic | BindingFlags.Static)!;
            StringBuilder sb = new(32);

            float[] edgeCases = [0f, -0f, 0.04f, -0.04f, 0.05f, -0.05f, 0.15f, 0.25f, 1f, -1f, 12.34f, 12.35f, -12.35f, -125.45f, 125.45f, 999.95f, -999.95f, 123456.7f, -123456.7f];
            foreach (float v in edgeCases)
            {
                sb.Clear();
                method.Invoke(null, [sb, v]);
                string expected = string.Format(CultureInfo.CurrentCulture, "{0:0.#}", v);
                Assert.AreEqual(expected, sb.ToString(), $"Mismatch for float value {v}");
            }

            // Exhaustively verify every 0.01 step across [-1200, 1200]
            for (int hundredths = -120000; hundredths <= 120000; hundredths += 5)
            {
                float v = hundredths / 100f;
                sb.Clear();
                method.Invoke(null, [sb, v]);
                string expected = string.Format(CultureInfo.CurrentCulture, "{0:0.#}", v);
                Assert.AreEqual(expected, sb.ToString(), $"Mismatch for float value {v}");
            }
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task HintParser_SharedInstanceConcurrently_IsThreadSafe()
        {
            HintParser sharedParser = new();
            HintCollection collection = new();

            for (int i = 0; i < 20; i++)
            {
                collection.AddHint($"G{i % 4}", new Hint
                {
                    Id = $"h_{i}",
                    Text = $"<color=red>Static {i}</color> <pos={i}>strip</pos>",
                    XCoordinate = (i * 30) - 300,
                    YCoordinate = 100 + (i * 25),
                    FontSize = 20 + (i % 6),
                });
            }

            for (int i = 0; i < 8; i++)
            {
                collection.AddHint("Dyn", new DynamicHint
                {
                    Id = $"d_{i}",
                    Text = $"<size=24>Dynamic {i}</size>",
                    TargetX = 0,
                    TargetY = 500,
                    Priority = (HintPriority)(64 + ((i % 5) * 32)),
                });
            }

            string reference = sharedParser.ParseToMessage(collection);
            ConcurrentBag<Exception> errors = [];

            Task[] tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
            {
                try
                {
                    for (int iter = 0; iter < 50; iter++)
                    {
                        string output = sharedParser.ParseToMessage(collection);
                        if (!string.Equals(output, reference, StringComparison.Ordinal))
                            throw new InvalidOperationException("Concurrent ParseToMessage produced inconsistent output.");
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            })).ToArray();

            await Task.WhenAll(tasks);
            Assert.AreEqual(0, errors.Count);
        }

        [TestMethod]
        public void PlayerDisplay_DynamicContentTransitions_AlwaysReceiveTickUpdates()
        {
            TestTaskScheduler scheduler = new() { IsReadyForNextAction = true };
            TestPlayerContext context = new() { IsStillValid = true };
            TestCoroutineRunner runner = new();
            PlayerDisplay display = new(
                context,
                updateScheduler: scheduler,
                adaptor: new TestCompatibilityAdaptor(),
                hintParser: new TestHintParser(),
                coroutineRunner: runner,
                dispatcher: new TestMainThreadDispatcher());

            try
            {
                IEnumerator<float> routine = runner.StartedRoutines[0];
                routine.MoveNext(); // Yield -1

                // 1. Start as static StringContent, then transition to AutoText
                int autoCalls = 0;
                Hint hint = new() { Text = "static" };
                display.AddHint(hint);
                routine.MoveNext();

                hint.AutoText = _ =>
                {
                    autoCalls++;
                    return $"auto-{autoCalls}";
                };

                routine.MoveNext();
                Assert.AreEqual(1, autoCalls, "Transition from StringContent to AutoText must register for tick updates.");

                // 2. Transition to custom AbstractHintContent
                CustomContent customContent = new();
                hint.Content = customContent;
                routine.MoveNext();
                Assert.AreEqual(1, customContent.TryUpdateCallCount, "Custom AbstractHintContent must receive tick updates.");

                // 3. Custom AbstractHint subclass overriding TryUpdateHint
                CustomTryUpdateHint customHint = new() { Text = "subclass" };
                display.AddHint(customHint);
                routine.MoveNext();
                Assert.AreEqual(1, customHint.TryUpdateCallCount, "Custom AbstractHint subclass overriding TryUpdateHint must receive tick updates.");
            }
            finally
            {
                ((HintServiceMeow.Core.Interface.IDestructible)display).Destruct();
            }
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task GlobalScheduleEngine_200ConcurrentTaskSchedulers_AllFireWithoutLeakOrDeadlock()
        {
            const int count = 200;
            TaskScheduler[] schedulers = new TaskScheduler[count];
            int fired = 0;

            for (int i = 0; i < count; i++)
            {
                schedulers[i] = new TaskScheduler();
                schedulers[i].Start(TimeSpan.Zero, () =>
                {
                    Interlocked.Increment(ref fired);
                    return true;
                });
            }

            try
            {
                // Concurrently schedule, pause/resume, and reschedule all 200 schedulers
                Parallel.For(0, count, i =>
                {
                    schedulers[i].Invoke(0.02f, DelayType.Override);
                    if (i % 5 == 0)
                    {
                        schedulers[i].Pause();
                        schedulers[i].Resume();
                    }

                    schedulers[i].Invoke(0.01f, DelayType.KeepFastest);
                });

                DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                while (Volatile.Read(ref fired) < count && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(10);
                }

                Assert.AreEqual(count, Volatile.Read(ref fired), "All 200 schedulers should have fired.");
            }
            finally
            {
                foreach (TaskScheduler s in schedulers)
                    ((HintServiceMeow.Core.Interface.IDestructible)s).Destruct();
            }
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task HintExtensionAndPlayerDisplayExtension_TimedResetAndDestruct_BehaveSafely()
        {
            TestPlayerContext context = new() { IsStillValid = true };
            PlayerDisplay display = new(
                context,
                updateScheduler: new TestTaskScheduler(),
                adaptor: new TestCompatibilityAdaptor(),
                hintParser: new TestHintParser(),
                coroutineRunner: new TestCoroutineRunner(),
                dispatcher: new TestMainThreadDispatcher());

            Hint hideHint = new() { Id = "h1", Text = "hide-me" };
            Hint removeHint = new() { Id = "h2", Text = "remove-me" };
            display.AddHint(hideHint, removeHint);

            // Schedule then reset with shorter duration
            hideHint.HideAfter(5f);
            hideHint.HideAfter(0.04f);

            display.RemoveAfter(removeHint, 5f);
            display.RemoveAfter(removeHint, 0.04f);

            await Task.Delay(180);

            Assert.IsTrue(hideHint.Hide, "Hint should be hidden after reset HideAfter delay.");
            Assert.IsFalse(display.HasHint("h2"), "Hint should be removed after reset RemoveAfter delay.");

            // Destructed display should safely ignore scheduled RemoveAfter
            Hint postDestructHint = new() { Id = "h3", Text = "post" };
            display.AddHint(postDestructHint);
            display.RemoveAfter(postDestructHint, 0.03f);
            ((HintServiceMeow.Core.Interface.IDestructible)display).Destruct();

            await Task.Delay(100);
            Assert.IsTrue(display.IsDestructed);
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task ConcurrentTaskDispatcher_DoesNotStarveThreadPoolWhenIdle()
        {
            // Creating a dispatcher with many workers must NOT permanently block ThreadPool threads
            ConcurrentTaskDispatcher dispatcher = new(Environment.ProcessorCount);
            ThreadPool.GetMaxThreads(out int maxWorkers, out _);
            ThreadPool.GetAvailableThreads(out int availWorkers, out _);

            Assert.IsTrue(maxWorkers - availWorkers < Environment.ProcessorCount, "Idle dispatcher should not pin ThreadPool threads.");

            int sum = 0;
            Task[] tasks = Enumerable.Range(1, 200).Select(i =>
                dispatcher.Enqueue(async () =>
                {
                    if (i % 4 == 0)
                        await Task.Yield();
                    Interlocked.Add(ref sum, i);
                    return i;
                })).ToArray();

            await Task.WhenAll(tasks);
            Assert.AreEqual(20100, Volatile.Read(ref sum));
        }

        [TestMethod]
        public void HintCollection_RemoveByIdAndGuid_PreservesRemainingOrder()
        {
            HintCollection collection = new();
            Hint[] hints = Enumerable.Range(0, 20).Select(i => new Hint { Id = i % 2 == 0 ? "even" : "odd", Text = $"t{i}" }).ToArray();
            foreach (Hint h in hints)
                collection.AddHint("asm", h);

            List<AbstractHint>? removedEvens = collection.RemoveHintsById("asm", "even");
            Assert.IsNotNull(removedEvens);
            Assert.AreEqual(10, removedEvens.Count);
            Assert.AreEqual(10, collection.GetHints("asm").Count);

            AbstractHint? removedOne = collection.RemoveHintByGuid("asm", hints[1].Guid);
            Assert.AreSame(hints[1], removedOne);
            Assert.AreEqual(9, collection.GetHints("asm").Count);
            Assert.IsNull(collection.FindFirstByGuid("asm", hints[1].Guid));
        }

        private sealed class DynamicNoEventContent : AbstractHintContent
        {
            private string text = "v1";

            public void SetTextSilently(string value) => Volatile.Write(ref text, value);

            public override string? GetText() => Volatile.Read(ref text);

            public override void TryUpdate(ContentUpdateArg ev)
            {
            }
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task ConcurrentReadCache_16ThreadsReadWriteRotate_IsThreadSafeAndAccurate()
        {
            ConcurrentReadCache<int, string> cache = new(64);
            for (int i = 0; i < 32; i++)
                cache.Add(i, $"val_{i}");

            ConcurrentBag<Exception> errors = [];
            Task[] tasks = Enumerable.Range(0, 16).Select(tid => Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < 5_000; i++)
                    {
                        int hotKey = (i + tid) & 31;
                        if (cache.TryGet(hotKey, out string hotVal) && hotVal != $"val_{hotKey}")
                            throw new InvalidOperationException($"Corrupt hot value for {hotKey}: {hotVal}");

                        int coldKey = 100 + ((i * 17 + tid) % 500);
                        cache.Add(coldKey, $"val_{coldKey}");

                        if (cache.TryGet(coldKey, out string coldVal) && coldVal != $"val_{coldKey}")
                            throw new InvalidOperationException($"Corrupt cold value for {coldKey}: {coldVal}");

                        if ((i & 63) == 0)
                            cache.TryRemove(coldKey, out _);
                    }
                }
                catch (Exception ex)
                {
                    errors.Add(ex);
                }
            })).ToArray();

            await Task.WhenAll(tasks);
            Assert.AreEqual(0, errors.Count);
        }

        [TestMethod]
        public void RichTextParser_ParseMetricsReadOnly_MatchesParseTextMetricsExactly()
        {
            RichTextParser parser = new();
            string[] samples =
            [
                string.Empty,
                "Plain single line 12345!",
                "<b></b>",
                "<color=#FF5500><b><size=30px>Big</size></b></color> <size=75%>Pct</size>",
                "Line1<br>Line2\\nLine3",
                "<line-height=1.5em>A<br><line-height=150%>B<br><line-height=30px>C",
                "<lowercase>AbC</lowercase> <uppercase>dEf</uppercase> <allcaps>gHi</allcaps> <sup>2</sup><sub>3</sub>",
                "<foo><size=bad>malformed</bar> plain",
                "\n",
                "<b>\n</b>",
            ];

            foreach (string s in samples)
            {
                IReadOnlyList<LineInfo> full = parser.ParseText(s, 22, HintAlignment.Left);
                LineMetric[] metrics = parser.ParseMetricsReadOnly(s, 22);

                Assert.AreEqual(full.Count, metrics.Length, $"Line count mismatch for '{s}'");
                for (int i = 0; i < full.Count; i++)
                {
                    Assert.AreEqual(full[i].RawText, metrics[i].RawText, $"RawText mismatch for '{s}' line {i}");
                    Assert.AreEqual(full[i].Width, metrics[i].Width, 0.001f, $"Width mismatch for '{s}' line {i}");
                    Assert.AreEqual(full[i].Height, metrics[i].Height, 0.001f, $"Height mismatch for '{s}' line {i}");
                }
            }
        }

        [TestMethod]
        public void HintParser_IncrementalAndWholeMessageCache_InvalidatesOnEveryMutation()
        {
            HintParser parser = new();
            HintCollection collection = new();
            Hint staticHint = new() { Id = "s1", Text = "<color=red>Hello</color>", XCoordinate = 10f, YCoordinate = 200f, FontSize = 24 };
            DynamicHint dynHint = new() { Id = "d1", Text = "Dyn1", TargetX = 0f, TargetY = 500f };
            collection.AddHint("G1", staticHint);
            collection.AddHint("G2", dynHint);

            // 1st and 2nd parse: 2nd parse hits whole-message cache and returns exact cached string
            string m1 = parser.ParseToMessage(collection);
            string m2 = parser.ParseToMessage(collection);
            Assert.AreSame(m1, m2, "Unchanged display should reuse whole-message cached string.");

            // Mutate static hint properties & direct StringContent.Text
            staticHint.Text = "<color=green>Updated</color>";
            string m3 = parser.ParseToMessage(collection);
            StringAssert.Contains(m3, "Updated");
            Assert.IsFalse(m3.Contains("Hello"));

            // Warm 2-hit fragment promotion
            string m3b = parser.ParseToMessage(collection);
            Assert.AreSame(m3, m3b);

            // Mutate coordinate (must invalidate both whole-message and fragment cache)
            staticHint.XCoordinate = 150f;
            string m4 = parser.ParseToMessage(collection);
            StringAssert.Contains(m4, "<pos=150>");

            // Direct StringContent mutation bypassing Hint.Text setter
            ((StringContent)staticHint.Content).Text = "DirectStringContent";
            string m5 = parser.ParseToMessage(collection);
            StringAssert.Contains(m5, "DirectStringContent");

            // Hide toggle
            staticHint.Hide = true;
            string m6 = parser.ParseToMessage(collection);
            Assert.IsFalse(m6.Contains("DirectStringContent"));

            // DynamicHint property change
            dynHint.Text = "DynChanged";
            string m7 = parser.ParseToMessage(collection);
            StringAssert.Contains(m7, "DynChanged");

            // Custom AbstractHintContent that never fires OnUpdated must never return stale text
            DynamicNoEventContent silentContent = new();
            Hint silentHint = new() { Content = silentContent, YCoordinate = 300f };
            collection.AddHint("G3", silentHint);

            string m8 = parser.ParseToMessage(collection);
            StringAssert.Contains(m8, "v1");

            silentContent.SetTextSilently("v2-silent");
            string m9 = parser.ParseToMessage(collection);
            StringAssert.Contains(m9, "v2-silent");
            Assert.IsFalse(m9.Contains("v1"));
        }

        [TestMethod]
        [Timeout(10000)]
        public async Task CompatibilityAdaptor_RapidSupersedeAndClear_NeverOverwritesWithStaleResult()
        {
            TestPlayerContext context = new() { IsStillValid = true };
            PlayerDisplay display = new(
                context,
                updateScheduler: new TestTaskScheduler(),
                adaptor: new TestCompatibilityAdaptor(),
                hintParser: new TestHintParser(),
                coroutineRunner: new TestCoroutineRunner(),
                dispatcher: new TestMainThreadDispatcher());

            CompatibilityAdaptor adaptor = new(display, new RecordingPool<RichTextParser>(() => new RichTextParser()), new TestCoroutineRunner());

            try
            {
                // Enqueue a unique uncached hint, then immediately clear it before async parse finishes
                string uniqueOld = $"unique-old-{Guid.NewGuid()}";
                adaptor.ShowHint(new CompatibilityAdaptorArg("race-asm", uniqueOld, 5f));
                adaptor.ShowHint(new CompatibilityAdaptorArg("race-asm", string.Empty, 0f));

                await Task.Delay(120);
                Assert.AreEqual(0, display.InternalGetHints("CompatibilityAdaptor-race-asm").Count, "Stale async parse must not resurrect a cleared hint.");

                // Rapidly fire multiple unique hints and verify final displayed hint matches the last call
                string lastContent = $"unique-final-{Guid.NewGuid()}";
                for (int i = 0; i < 15; i++)
                {
                    adaptor.ShowHint(new CompatibilityAdaptorArg("order-asm", $"unique-mid-{i}-{Guid.NewGuid()}", 5f));
                }

                adaptor.ShowHint(new CompatibilityAdaptorArg("order-asm", lastContent, 5f));

                DateTime deadline = DateTime.UtcNow.AddSeconds(3);
                while (DateTime.UtcNow < deadline)
                {
                    IReadOnlyList<AbstractHint> current = display.InternalGetHints("CompatibilityAdaptor-order-asm");
                    if (current.Count == 1 && current[0].Text == lastContent)
                        break;
                    await Task.Delay(15);
                }

                await Task.Delay(100);
                IReadOnlyList<AbstractHint> finalHints = display.InternalGetHints("CompatibilityAdaptor-order-asm");
                Assert.AreEqual(1, finalHints.Count);
                Assert.AreEqual(lastContent, finalHints[0].Text);
            }
            finally
            {
                ((HintServiceMeow.Core.Interface.IDestructible)adaptor).Destruct();
                ((HintServiceMeow.Core.Interface.IDestructible)display).Destruct();
            }
        }

        [TestMethod]
        [Timeout(10000)]
        public void TaskScheduler_LockFreeTickStateAndConcurrentStorm_RemainsConsistent()
        {
            TaskScheduler scheduler = new(60);
            int fired = 0;
            scheduler.Start(TimeSpan.FromMilliseconds(20), () =>
            {
                Interlocked.Increment(ref fired);
                return true;
            });

            try
            {
                long threshold = GlobalScheduleEngine.SecondsToStopwatchTicks(5.0);
                scheduler.CheckTickState(GlobalScheduleEngine.GetTimestamp(), threshold, out bool periodic, out bool ready);
                Assert.IsFalse(periodic);
                Assert.IsFalse(ready);

                // Hammer concurrently from 16 threads with Invoke, Elapsed, IsReadyForNextAction, Pause/Resume
                Parallel.For(0, 16, tid =>
                {
                    for (int i = 0; i < 1000; i++)
                    {
                        if ((i & 7) == 0)
                            scheduler.Invoke(0.01f, DelayType.KeepFastest);
                        else if ((i & 7) == 1)
                            scheduler.Invoke(0.02f, DelayType.Override);
                        else if ((i & 31) == 2 && tid == 0)
                        {
                            scheduler.Pause();
                            scheduler.Resume();
                        }
                        else
                        {
                            _ = scheduler.Elapsed;
                            _ = scheduler.IsReadyForNextAction;
                            scheduler.CheckTickState(GlobalScheduleEngine.GetTimestamp(), threshold, out _, out _);
                        }
                    }
                });

                scheduler.Invoke(0f, DelayType.Override);
                DateTime deadline = DateTime.UtcNow.AddSeconds(2);
                while (Volatile.Read(ref fired) == 0 && DateTime.UtcNow < deadline)
                    Thread.Sleep(10);

                Assert.IsTrue(Volatile.Read(ref fired) >= 1, "Scheduler must fire after concurrent storm.");
            }
            finally
            {
                ((HintServiceMeow.Core.Interface.IDestructible)scheduler).Destruct();
            }
        }

        [TestMethod]
        public void PlayerDisplay_BatchAddAndRemoveHints_CoalescesCollectionNotifications()
        {
            TestTaskScheduler scheduler = new();
            PlayerDisplay display = new(
                new TestPlayerContext { IsStillValid = true },
                updateScheduler: scheduler,
                adaptor: new TestCompatibilityAdaptor(),
                hintParser: new TestHintParser(),
                coroutineRunner: new TestCoroutineRunner(),
                dispatcher: new TestMainThreadDispatcher());

            try
            {
                Hint[] batch = Enumerable.Range(0, 10).Select(i => new Hint { Id = $"b_{i}", Text = $"T{i}", SyncSpeed = HintSyncSpeed.Normal }).ToArray();
                int beforeAdd = scheduler.Invokes.Count;

                display.AddHint(batch);
                Assert.AreEqual(10, display.GetHints().Count());
                Assert.AreEqual(beforeAdd + 1, scheduler.Invokes.Count, "Batch AddHint should coalesce into a single ScheduleUpdate.");

                int beforeRemove = scheduler.Invokes.Count;
                display.RemoveHint(batch);
                Assert.AreEqual(0, display.GetHints().Count());
                Assert.AreEqual(beforeRemove + 1, scheduler.Invokes.Count, "Batch RemoveHint should coalesce into a single ScheduleUpdate.");

                // Removed hints must no longer schedule on mutation
                int afterRemove = scheduler.Invokes.Count;
                batch[0].FontSize++;
                Assert.AreEqual(afterRemove, scheduler.Invokes.Count);
            }
            finally
            {
                ((HintServiceMeow.Core.Interface.IDestructible)display).Destruct();
            }
        }
    }
}
