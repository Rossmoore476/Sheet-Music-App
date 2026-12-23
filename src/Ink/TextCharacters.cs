using System.Collections.Generic;

namespace Sheet_Music_App.Ink
{
    /// <summary>A character that isn't on the keyboard (or a few that go together, such as pp), to add to a text box.</summary>
    internal sealed record TextCharacter(string Text, string Name)
    {
        /// <summary>
        /// The Text tab's special characters, in order. Each is in every one of <see cref="TextLook.Fonts"/>, or in the font for
        /// those they don't have (PdfFonts.SymbolFont), so it's the same on the screen and in a PDF.
        /// </summary>
        public static readonly IReadOnlyList<TextCharacter> All = new TextCharacter[]
        {
            // Accidentals.
            new("\u266F", "Sharp"),
            new("\u266D", "Flat"),
            new("\u266E", "Natural"),
            new("\U0001D12A", "Double sharp"),
            new("\U0001D12B", "Double flat"),
            // Notes.
            new("\U0001D15D", "Whole note"),
            new("\U0001D15E", "Half note"),
            new("\u2669", "Quarter note"),
            new("\u266A", "Eighth note"),
            new("\U0001D161", "Sixteenth note"),
            new("\u266B", "Beamed eighth notes"),
            new("\u266C", "Beamed sixteenth notes"),
            // Rests.
            new("\U0001D13B", "Whole rest"),
            new("\U0001D13C", "Half rest"),
            new("\U0001D13D", "Quarter rest"),
            new("\U0001D13E", "Eighth rest"),
            new("\U0001D13F", "Sixteenth rest"),
            // Dynamics.
            new("\U0001D18F\U0001D18F", "Pianissimo"),
            new("\U0001D18F", "Piano"),
            new("\U0001D190\U0001D18F", "Mezzo piano"),
            new("\U0001D190\U0001D191", "Mezzo forte"),
            new("\U0001D191", "Forte"),
            new("\U0001D191\U0001D191", "Fortissimo"),
            new("\U0001D191\U0001D18F", "Fortepiano"),
            new("\U0001D18D\U0001D191\U0001D18E", "Sforzando"),
            // Phrasing and holds.
            new("\U0001D110", "Fermata"),
            new("\U0001D112", "Breath mark"),
            new("\U0001D113", "Caesura"),
            new("\U0001D192", "Crescendo"),
            new("\U0001D193", "Decrescendo"),
            // Navigation.
            new("\U0001D10B", "Segno"),
            new("\U0001D10C", "Coda"),
            new("\U0001D106", "Start repeat"),
            new("\U0001D107", "End repeat"),
            // Rehearsal notes.
            new("\u2192", "Right arrow"),
            new("\u2190", "Left arrow"),
            new("\u2191", "Up arrow"),
            new("\u2193", "Down arrow"),
            new("\u2197", "Up and right arrow"),
            new("\u2198", "Down and right arrow"),
            new("\u2713", "Check mark"),
            new("\u2717", "Cross"),
            new("\u2605", "Star"),
            new("\U0001F453", "Glasses"),
            new("\u26A0", "Caution"),
            // Clefs and meter.
            new("\U0001D11E", "Treble clef"),
            new("\U0001D122", "Bass clef"),
            new("\U0001D121", "Alto or tenor clef"),
            new("\U0001D134", "Common time"),
            new("\U0001D135", "Cut time"),
            // Ornaments.
            new("\U0001D196", "Trill"),
            new("\U0001D197", "Turn"),
            new("\U0001D198", "Inverted turn"),
            // Chord symbols.
            new("\u25B3", "Major seventh"),
            new("\u00B0", "Diminished"),
            new("\u00F8", "Half-diminished"),
            new("\u2076", "Raised 6"),
            new("\u2077", "Raised 7"),
            new("\u2079", "Raised 9"),
        };
    }
}
