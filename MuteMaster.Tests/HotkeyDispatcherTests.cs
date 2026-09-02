using System.Collections.Generic;
using System.Windows.Input;
using MuteMaster.Core.Hotkeys;
using Xunit;

namespace MuteMaster.Tests
{
    public class HotkeyDispatcherTests
    {
        private const int Debounce = 60;

        private sealed class Clock { public long Now; }

        private static InputChord Chord(string text)
        {
            Assert.True(InputChord.TryParse(text, out var chord));
            return chord;
        }

        private static HotkeyRegistration Reg(string name, string chord, HotkeyMode mode, bool swallow = false)
            => new()
            {
                Name = name,
                Chord = Chord(chord),
                Mode = mode,
                Swallow = swallow
            };

        private static (HotkeyDispatcher d, List<HotkeyAction> log, Clock clock) Build(
            params HotkeyRegistration[] regs) => Build(Debounce, regs);

        private static (HotkeyDispatcher d, List<HotkeyAction> log, Clock clock) Build(
            int debounceMs, params HotkeyRegistration[] regs)
        {
            var log = new List<HotkeyAction>();
            var clock = new Clock();
            var d = new HotkeyDispatcher(a => log.Add(a), () => clock.Now, debounceMs);
            d.SetBindings(regs);
            return (d, log, clock);
        }

        private static int Vk(string chord) => Chord(chord).VirtualKey;

        // -- Toggle behaviour ------------------------------------------

        /// <summary>
        /// The regression that motivated the rewrite: the old worker was
        /// level-triggered, so two fast presses collapsed into one toggle.
        /// </summary>
        [Fact]
        public void TwoRapidTogglePressesProduceTwoActions()
        {
            var (d, log, _) = Build(Reg("mic", "F8", HotkeyMode.Toggle));
            int vk = Vk("F8");

            d.ProcessKey(vk, true, ModifierKeys.None);
            d.ProcessKey(vk, false, ModifierKeys.None);
            d.ProcessKey(vk, true, ModifierKeys.None);
            d.ProcessKey(vk, false, ModifierKeys.None);

            Assert.Equal(2, log.Count);
            Assert.All(log, a => Assert.True(a.IsPress));
        }

        [Fact]
        public void AutoRepeatProducesASingleAction()
        {
            var (d, log, _) = Build(Reg("mic", "F8", HotkeyMode.Toggle));
            int vk = Vk("F8");

            d.ProcessKey(vk, true, ModifierKeys.None);
            for (int i = 0; i < 20; i++) d.ProcessKey(vk, true, ModifierKeys.None);
            d.ProcessKey(vk, false, ModifierKeys.None);

            Assert.Single(log);
        }

        [Fact]
        public void ToggleRequiresExactModifiers()
        {
            var (d, log, _) = Build(Reg("mic", "Ctrl+Shift+M", HotkeyMode.Toggle));
            int vk = Vk("Ctrl+Shift+M");

            // An extra Alt means this is somebody else's shortcut.
            d.ProcessKey(vk, true, ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt);
            Assert.Empty(log);

            d.ProcessKey(vk, true, ModifierKeys.Control | ModifierKeys.Shift);
            Assert.Single(log);
        }

        [Fact]
        public void SwallowIsLatchedSoTheReleaseCannotLeak()
        {
            var (d, _, _) = Build(Reg("mic", "Ctrl+M", HotkeyMode.Toggle, swallow: true));
            int vk = Vk("Ctrl+M");

            Assert.True(d.ProcessKey(vk, true, ModifierKeys.Control));

            // Ctrl released before the key: the up must still be swallowed,
            // otherwise the foreground app sees an orphan key-up.
            Assert.True(d.ProcessKey(vk, false, ModifierKeys.None));
        }

        [Fact]
        public void PassThroughBindingsNeverSwallow()
        {
            var (d, log, _) = Build(Reg("mic", "Ctrl+M", HotkeyMode.Toggle, swallow: false));
            int vk = Vk("Ctrl+M");

            Assert.False(d.ProcessKey(vk, true, ModifierKeys.Control));
            Assert.False(d.ProcessKey(vk, false, ModifierKeys.None));
            Assert.Single(log);
        }

        [Fact]
        public void SuspendSwallowKeepsBindingsLiveButVisible()
        {
            var (d, log, _) = Build(Reg("mic", "Ctrl+M", HotkeyMode.Toggle, swallow: true));
            d.SuspendSwallow = true;

            Assert.False(d.ProcessKey(Vk("Ctrl+M"), true, ModifierKeys.Control));
            Assert.Single(log);
        }

        // -- Hold behaviour --------------------------------------------

        [Fact]
        public void HoldEmitsPressAndReleaseInOrder()
        {
            var (d, log, clock) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            int vk = Vk("F8");

            d.ProcessKey(vk, true, ModifierKeys.None);
            d.ProcessKey(vk, false, ModifierKeys.None);
            clock.Now += Debounce + 1;
            d.Tick();

            d.ProcessKey(vk, true, ModifierKeys.None);
            d.ProcessKey(vk, false, ModifierKeys.None);
            clock.Now += Debounce + 1;
            d.Tick();

            Assert.Equal(new[] { true, false, true, false }, log.ConvertAll(a => a.IsPress));
        }

        [Fact]
        public void HoldToleratesExtraModifiers()
        {
            // A stray Shift while talking must not drop the mic.
            var (d, log, _) = Build(Reg("ptt", "Ctrl+M", HotkeyMode.Hold));

            d.ProcessKey(Vk("Ctrl+M"), true, ModifierKeys.Control | ModifierKeys.Shift);
            Assert.Single(log);
            Assert.True(log[0].IsPress);
        }

        [Fact]
        public void ReleaseWithoutAPressIsIgnored()
        {
            // Binding created while the key was already held.
            var (d, log, _) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            Assert.False(d.ProcessKey(Vk("F8"), false, ModifierKeys.None));
            Assert.Empty(log);
        }

        /// <summary>
        /// Some keyboards express auto-repeat as KEYUP/KEYDOWN pairs. Without
        /// debouncing that released and re-engaged the hold many times a
        /// second — the mic visibly flickering while the key was still held.
        /// </summary>
        [Fact]
        public void RepeatArtifactDoesNotReleaseAHeldKey()
        {
            var (d, log, clock) = Build(Reg("ptm", "F8", HotkeyMode.Hold));
            int vk = Vk("F8");

            d.ProcessKey(vk, true, ModifierKeys.None);
            log.Clear();

            // Five spurious up/down pairs, each well inside the debounce window.
            for (int i = 0; i < 5; i++)
            {
                d.ProcessKey(vk, false, ModifierKeys.None);
                clock.Now += 20;
                d.Tick();                                  // must not fire yet
                d.ProcessKey(vk, true, ModifierKeys.None); // repeat cancels it
                clock.Now += 10;
            }

            d.Tick();
            Assert.Empty(log);

            // The genuine release still works.
            d.ProcessKey(vk, false, ModifierKeys.None);
            clock.Now += Debounce + 1;
            d.Tick();

            Assert.Single(log);
            Assert.False(log[0].IsPress);
        }

        [Fact]
        public void GenuineReleaseIsNotEmittedBeforeTheDebounceExpires()
        {
            var (d, log, clock) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            int vk = Vk("F8");

            d.ProcessKey(vk, true, ModifierKeys.None);
            log.Clear();

            d.ProcessKey(vk, false, ModifierKeys.None);
            Assert.Empty(log);

            clock.Now += Debounce - 1;
            d.Tick();
            Assert.Empty(log);

            clock.Now += 2;
            d.Tick();
            Assert.Single(log);
            Assert.False(log[0].IsPress);
        }

        [Fact]
        public void ZeroDebounceReleasesImmediately()
        {
            var (d, log, _) = Build(0, Reg("ptt", "F8", HotkeyMode.Hold));
            int vk = Vk("F8");

            d.ProcessKey(vk, true, ModifierKeys.None);
            d.ProcessKey(vk, false, ModifierKeys.None);

            Assert.Equal(new[] { true, false }, log.ConvertAll(a => a.IsPress));
        }

        // -- Watchdog --------------------------------------------------

        /// <summary>
        /// GetAsyncKeyState can misread a key that is genuinely held. Releasing
        /// on a single negative sample interrupted real holds.
        /// </summary>
        [Fact]
        public void WatchdogNeedsConsecutiveMissesBeforeReleasing()
        {
            var (d, log, _) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            d.ProcessKey(Vk("F8"), true, ModifierKeys.None);
            log.Clear();

            for (int i = 1; i < HotkeyDispatcher.WatchdogMissesBeforeRelease; i++)
            {
                d.Watchdog(_ => false);
                Assert.Empty(log);
            }

            d.Watchdog(_ => false);
            Assert.Single(log);
            Assert.False(log[0].IsPress);
        }

        [Fact]
        public void WatchdogMissCounterResetsWhenTheKeyReadsDownAgain()
        {
            var (d, log, _) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            d.ProcessKey(Vk("F8"), true, ModifierKeys.None);
            log.Clear();

            d.Watchdog(_ => false);   // transient misread
            d.Watchdog(_ => true);    // key is fine, counter resets
            d.Watchdog(_ => false);
            d.Watchdog(_ => false);

            Assert.Empty(log);
        }

        [Fact]
        public void WatchdogStillRecoversAGenuinelyLostKeyUp()
        {
            var (d, log, _) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            d.ProcessKey(Vk("F8"), true, ModifierKeys.None);
            log.Clear();

            for (int i = 0; i < HotkeyDispatcher.WatchdogMissesBeforeRelease; i++)
                d.Watchdog(_ => false);

            Assert.Single(log);
            Assert.False(log[0].IsPress);

            // And it must not fire again on later sweeps.
            log.Clear();
            for (int i = 0; i < 5; i++) d.Watchdog(_ => false);
            Assert.Empty(log);
        }

        [Fact]
        public void WatchdogLeavesAGenuinelyHeldKeyAlone()
        {
            var (d, log, _) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            d.ProcessKey(Vk("F8"), true, ModifierKeys.None);
            log.Clear();

            for (int i = 0; i < 10; i++) d.Watchdog(_ => true);
            Assert.Empty(log);
        }

        /// <summary>
        /// Auto-repeat can stall for longer than the debounce window. Releasing
        /// during such a gap unmuted for a single frame while the key was still
        /// held, so the physical key state is the authority.
        /// </summary>
        [Fact]
        public void TickDoesNotReleaseWhileTheKeyIsStillPhysicallyDown()
        {
            var (d, log, clock) = Build(Reg("ptm", "F8", HotkeyMode.Hold));
            int vk = Vk("F8");

            d.ProcessKey(vk, true, ModifierKeys.None);
            log.Clear();

            d.ProcessKey(vk, false, ModifierKeys.None);
            clock.Now += Debounce + 1;

            // A long gap between repeats, but the key never actually came up.
            d.Tick(_ => true);
            Assert.Empty(log);

            // The next repeat must be seen as auto-repeat, not a fresh press.
            d.ProcessKey(vk, true, ModifierKeys.None);
            Assert.Empty(log);

            // And a genuine release still ends the hold.
            d.ProcessKey(vk, false, ModifierKeys.None);
            clock.Now += Debounce + 1;
            d.Tick(_ => false);

            Assert.Single(log);
            Assert.False(log[0].IsPress);
        }

        [Fact]
        public void TickReleasesOnceTheKeyIsGenuinelyUp()
        {
            var (d, log, clock) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            int vk = Vk("F8");

            d.ProcessKey(vk, true, ModifierKeys.None);
            d.ProcessKey(vk, false, ModifierKeys.None);
            clock.Now += Debounce + 1;
            d.Tick(_ => false);

            Assert.Equal(new[] { true, false }, log.ConvertAll(a => a.IsPress));
        }

        // -- Lifecycle -------------------------------------------------

        [Fact]
        public void RebindingReleasesAnEngagedHold()
        {
            var log = new List<HotkeyAction>();
            var clock = new Clock();
            var d = new HotkeyDispatcher(a => log.Add(a), () => clock.Now, Debounce);
            d.SetBindings(new[] { Reg("ptt", "F8", HotkeyMode.Hold) });

            d.ProcessKey(Vk("F8"), true, ModifierKeys.None);
            log.Clear();

            // Changing settings mid-press must not leave the mic open.
            d.SetBindings(new[] { Reg("ptt", "F9", HotkeyMode.Hold) });

            Assert.Single(log);
            Assert.False(log[0].IsPress);
            Assert.Equal("ptt", log[0].Name);
        }

        [Fact]
        public void ReleaseAllFlushesAPendingRelease()
        {
            var (d, log, _) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            int vk = Vk("F8");

            d.ProcessKey(vk, true, ModifierKeys.None);
            d.ProcessKey(vk, false, ModifierKeys.None);   // deferred
            log.Clear();

            d.ReleaseAll();

            Assert.Single(log);
            Assert.False(log[0].IsPress);
        }

        [Fact]
        public void MouseButtonsDriveBindings()
        {
            var (d, log, _) = Build(Reg("mic", "Mouse4", HotkeyMode.Toggle, swallow: true));

            Assert.True(d.ProcessMouse(MouseTrigger.XButton1, true, ModifierKeys.None));
            Assert.True(d.ProcessMouse(MouseTrigger.XButton1, false, ModifierKeys.None));
            Assert.Single(log);

            // A different button is none of our business.
            Assert.False(d.ProcessMouse(MouseTrigger.Middle, true, ModifierKeys.None));
            Assert.Single(log);
        }
    }
}
