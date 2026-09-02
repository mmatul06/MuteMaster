using System.Collections.Generic;
using System.Windows.Input;
using MuteMaster.Core.Hotkeys;
using Xunit;

namespace MuteMaster.Tests
{
    public class HotkeyDispatcherTests
    {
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

        private static (HotkeyDispatcher, List<HotkeyAction>) Build(params HotkeyRegistration[] regs)
        {
            var log = new List<HotkeyAction>();
            var d = new HotkeyDispatcher(a => log.Add(a));
            d.SetBindings(regs);
            return (d, log);
        }

        private static int Vk(string chord) => Chord(chord).VirtualKey;

        /// <summary>
        /// The regression that motivated the rewrite: the old worker was
        /// level-triggered, so two fast presses collapsed into one toggle.
        /// </summary>
        [Fact]
        public void TwoRapidTogglePressesProduceTwoActions()
        {
            var (d, log) = Build(Reg("mic", "F8", HotkeyMode.Toggle));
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
            var (d, log) = Build(Reg("mic", "F8", HotkeyMode.Toggle));
            int vk = Vk("F8");

            d.ProcessKey(vk, true, ModifierKeys.None);
            for (int i = 0; i < 20; i++) d.ProcessKey(vk, true, ModifierKeys.None);
            d.ProcessKey(vk, false, ModifierKeys.None);

            Assert.Single(log);
        }

        [Fact]
        public void HoldEmitsPressAndReleaseInOrder()
        {
            var (d, log) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            int vk = Vk("F8");

            d.ProcessKey(vk, true, ModifierKeys.None);
            d.ProcessKey(vk, false, ModifierKeys.None);
            d.ProcessKey(vk, true, ModifierKeys.None);
            d.ProcessKey(vk, false, ModifierKeys.None);

            Assert.Equal(4, log.Count);
            Assert.Equal(new[] { true, false, true, false }, log.ConvertAll(a => a.IsPress));
        }

        [Fact]
        public void ToggleRequiresExactModifiers()
        {
            var (d, log) = Build(Reg("mic", "Ctrl+Shift+M", HotkeyMode.Toggle));
            int vk = Vk("Ctrl+Shift+M");

            // An extra Alt means this is somebody else's shortcut.
            d.ProcessKey(vk, true, ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt);
            Assert.Empty(log);

            d.ProcessKey(vk, true, ModifierKeys.Control | ModifierKeys.Shift);
            Assert.Single(log);
        }

        [Fact]
        public void HoldToleratesExtraModifiers()
        {
            // A stray Shift while talking must not drop the mic.
            var (d, log) = Build(Reg("ptt", "Ctrl+M", HotkeyMode.Hold));
            int vk = Vk("Ctrl+M");

            d.ProcessKey(vk, true, ModifierKeys.Control | ModifierKeys.Shift);
            Assert.Single(log);
            Assert.True(log[0].IsPress);
        }

        [Fact]
        public void SwallowIsLatchedSoTheReleaseCannotLeak()
        {
            var (d, _) = Build(Reg("mic", "Ctrl+M", HotkeyMode.Toggle, swallow: true));
            int vk = Vk("Ctrl+M");

            Assert.True(d.ProcessKey(vk, true, ModifierKeys.Control));

            // Ctrl released before the key: the up must still be swallowed,
            // otherwise the foreground app sees an orphan key-up.
            Assert.True(d.ProcessKey(vk, false, ModifierKeys.None));
        }

        [Fact]
        public void PassThroughBindingsNeverSwallow()
        {
            var (d, log) = Build(Reg("mic", "Ctrl+M", HotkeyMode.Toggle, swallow: false));
            int vk = Vk("Ctrl+M");

            Assert.False(d.ProcessKey(vk, true, ModifierKeys.Control));
            Assert.False(d.ProcessKey(vk, false, ModifierKeys.None));
            Assert.Single(log);
        }

        [Fact]
        public void SuspendSwallowKeepsBindingsLiveButVisible()
        {
            var (d, log) = Build(Reg("mic", "Ctrl+M", HotkeyMode.Toggle, swallow: true));
            d.SuspendSwallow = true;
            int vk = Vk("Ctrl+M");

            Assert.False(d.ProcessKey(vk, true, ModifierKeys.Control));
            Assert.Single(log);
        }

        [Fact]
        public void ReleaseWithoutAPressIsIgnored()
        {
            // Binding created while the key was already held.
            var (d, log) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            Assert.False(d.ProcessKey(Vk("F8"), false, ModifierKeys.None));
            Assert.Empty(log);
        }

        [Fact]
        public void WatchdogReleasesAHoldWhoseKeyUpWasLost()
        {
            var (d, log) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            d.ProcessKey(Vk("F8"), true, ModifierKeys.None);
            log.Clear();

            // Alt-Tab, a UAC prompt or an RDP drop ate the key-up.
            d.Watchdog(_ => false);

            Assert.Single(log);
            Assert.False(log[0].IsPress);

            // And it must not fire again on the next sweep.
            log.Clear();
            d.Watchdog(_ => false);
            Assert.Empty(log);
        }

        [Fact]
        public void WatchdogLeavesAGenuinelyHeldKeyAlone()
        {
            var (d, log) = Build(Reg("ptt", "F8", HotkeyMode.Hold));
            d.ProcessKey(Vk("F8"), true, ModifierKeys.None);
            log.Clear();

            d.Watchdog(_ => true);
            Assert.Empty(log);
        }

        [Fact]
        public void RebindingReleasesAnEngagedHold()
        {
            var log = new List<HotkeyAction>();
            var d = new HotkeyDispatcher(a => log.Add(a));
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
        public void MouseButtonsDriveBindings()
        {
            var (d, log) = Build(Reg("mic", "Mouse4", HotkeyMode.Toggle, swallow: true));

            Assert.True(d.ProcessMouse(MouseTrigger.XButton1, true, ModifierKeys.None));
            Assert.True(d.ProcessMouse(MouseTrigger.XButton1, false, ModifierKeys.None));
            Assert.Single(log);

            // A different button is none of our business.
            Assert.False(d.ProcessMouse(MouseTrigger.Middle, true, ModifierKeys.None));
            Assert.Single(log);
        }
    }
}
