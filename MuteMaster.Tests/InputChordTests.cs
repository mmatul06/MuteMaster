using System.Windows.Input;
using MuteMaster.Core.Hotkeys;
using Xunit;

namespace MuteMaster.Tests
{
    public class InputChordTests
    {
        // Every hotkey these users already have on disk must still parse.
        [Theory]
        [InlineData("Ctrl+Shift+M")]
        [InlineData("Ctrl+Shift+S")]
        [InlineData("Ctrl+Shift+O")]
        [InlineData("Ctrl+O")]
        [InlineData("PageUp")]
        [InlineData("Next")]
        [InlineData("F8")]
        [InlineData("Alt+F4")]
        public void LegacyStringsRoundTrip(string text)
        {
            Assert.True(InputChord.TryParse(text, out var chord));
            Assert.Equal(text, chord.Format());
        }

        [Theory]
        [InlineData("MouseMiddle", MouseTrigger.Middle)]
        [InlineData("MiddleMouse", MouseTrigger.Middle)]
        [InlineData("MMB", MouseTrigger.Middle)]
        [InlineData("Mouse4", MouseTrigger.XButton1)]
        [InlineData("XButton1", MouseTrigger.XButton1)]
        [InlineData("Mouse5", MouseTrigger.XButton2)]
        [InlineData("XButton2", MouseTrigger.XButton2)]
        public void MouseTokensAndAliasesParse(string text, MouseTrigger expected)
        {
            Assert.True(InputChord.TryParse(text, out var chord));
            Assert.Equal(TriggerKind.Mouse, chord.Kind);
            Assert.Equal(expected, chord.Mouse);
        }

        [Fact]
        public void MouseAliasesNormaliseToCanonicalForm()
        {
            Assert.True(InputChord.TryParse("xbutton1", out var chord));
            Assert.Equal("Mouse4", chord.Format());
        }

        [Fact]
        public void ModifiersCombineWithMouseButtons()
        {
            Assert.True(InputChord.TryParse("Ctrl+Mouse4", out var chord));
            Assert.Equal(ModifierKeys.Control, chord.Modifiers);
            Assert.Equal(MouseTrigger.XButton1, chord.Mouse);
            Assert.Equal("Ctrl+Mouse4", chord.Format());
        }

        [Theory]
        [InlineData("ctrl+shift+m")]
        [InlineData("CONTROL+SHIFT+M")]
        public void ParsingIsCaseInsensitiveAndNormalises(string text)
        {
            Assert.True(InputChord.TryParse(text, out var chord));
            Assert.Equal("Ctrl+Shift+M", chord.Format());
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        [InlineData("Ctrl+")]
        [InlineData("NotAKey")]
        [InlineData("Hyper+M")]
        [InlineData("Mouse9")]
        public void GarbageDoesNotParse(string? text)
        {
            Assert.False(InputChord.TryParse(text, out var chord));
            Assert.False(chord.IsSet);
        }

        // The two chords that actually bit the user.
        [Theory]
        [InlineData("Ctrl+O", false)]      // modifier combo -> stays visible to apps
        [InlineData("PageUp", false)]      // bare navigation key -> stays visible
        [InlineData("P", false)]           // bare printable -> stays visible
        [InlineData("Ctrl+Shift+M", false)]
        [InlineData("F8", false)]          // widely bound, do not steal
        [InlineData("F13", true)]          // effectively unused
        [InlineData("Pause", true)]
        [InlineData("Mouse4", true)]       // Back button: passing it through navigates
        [InlineData("Mouse5", true)]
        [InlineData("MouseMiddle", false)] // autoscroll / close tab / paste
        public void DefaultSwallowPolicy(string text, bool expectedSwallow)
        {
            Assert.True(InputChord.TryParse(text, out var chord));
            Assert.Equal(expectedSwallow, chord.DefaultSwallow());
        }

        [Theory]
        [InlineData("Tab")]
        [InlineData("Return")]
        [InlineData("Escape")]
        [InlineData("Space")]
        [InlineData("Back")]
        [InlineData("Delete")]
        [InlineData("LeftCtrl")]
        [InlineData("LWin")]
        public void BareDestructiveKeysAreBlocked(string text)
        {
            Assert.True(InputChord.TryParse(text, out var chord));
            Assert.True(chord.IsBlocked());
        }

        [Theory]
        [InlineData("Ctrl+Tab")]
        [InlineData("Ctrl+Shift+M")]
        [InlineData("Mouse4")]
        public void ReasonableChordsAreNotBlocked(string text)
        {
            Assert.True(InputChord.TryParse(text, out var chord));
            Assert.False(chord.IsBlocked());
        }

        [Theory]
        [InlineData("PageUp", true)]
        [InlineData("P", true)]
        [InlineData("Ctrl+O", false)]     // has a modifier, far less disruptive
        [InlineData("F13", false)]
        [InlineData("Mouse4", false)]
        public void RiskyToSwallowFlagsBareTypingKeys(string text, bool expected)
        {
            Assert.True(InputChord.TryParse(text, out var chord));
            Assert.Equal(expected, chord.IsRiskyToSwallow());
        }
    }
}
