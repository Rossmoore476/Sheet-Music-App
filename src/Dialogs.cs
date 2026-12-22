using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Sheet_Music_App
{
    /// <summary>ContentDialogs made in code, set up to look and behave like the rest of the app's.</summary>
    internal static class Dialogs
    {
        /// <summary>
        /// The width of the content of the dialogs that match one another: Adjust preview, Delete piece, Delete project and
        /// Import project. Fixed, so a dialog isn't as wide as its longest line (a piece's or project's name in it): room
        /// for Adjust preview's page (at most 360 wide) with some to spare.
        /// </summary>
        public const double ContentWidth = 400;

        /// <summary>A dialog's text, as wide as <see cref="ContentWidth"/>, wrapped.</summary>
        public static TextBlock Text(string text) =>
            new() { Text = text, TextWrapping = TextWrapping.Wrap, Width = ContentWidth };

        public static ContentDialog Create(FrameworkElement owner, string title, object content, string? primaryButtonText,
            string closeButtonText, ContentDialogButton defaultButton = ContentDialogButton.Primary)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = content,
                CloseButtonText = closeButtonText,
                DefaultButton = defaultButton,
            };
            if (primaryButtonText != null) dialog.PrimaryButtonText = primaryButtonText;
            Prepare(dialog, owner);
            return dialog;
        }

        /// <summary>Asks whether to save first: Save (Primary), Don't save (Secondary), or Cancel (None).</summary>
        public static async Task<ContentDialogResult> AskToSaveAsync(FrameworkElement owner, string title, string text)
        {
            var dialog = Create(owner, title, Text(text), "Save", "Cancel");
            dialog.SecondaryButtonText = "Don't save";
            return await dialog.ShowAsync();
        }

        /// <summary>A message with an OK button.</summary>
        public static async Task ShowMessageAsync(FrameworkElement owner, string title, string text)
        {
            await Create(owner, title, text, null, "OK", ContentDialogButton.Close).ShowAsync();
        }

        /// <summary>
        /// Gives a dialog the current dialog style, the owner's window and the owner's theme. (Also for dialogs defined in
        /// XAML, such as <see cref="ImportProjectDialog"/>.)
        /// </summary>
        public static void Prepare(ContentDialog dialog, FrameworkElement owner)
        {
            // A dialog made in code doesn't get WinUI's current dialog style by itself.
            if (Application.Current.Resources.TryGetValue("DefaultContentDialogStyle", out var style) && style is Style dialogStyle)
            {
                dialog.Style = dialogStyle;
            }
            if (owner.XamlRoot != null) dialog.XamlRoot = owner.XamlRoot;
            // A dialog isn't inside the page, so it doesn't follow the app's theme (Settings sets it on the window's
            // content) unless told to: after a switch from the system's theme it kept the system's.
            dialog.RequestedTheme = owner.ActualTheme;
        }
    }
}
