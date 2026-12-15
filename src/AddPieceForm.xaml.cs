using System;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Sheet_Music_App
{
    /// <summary>
    /// The Add piece dialog: a title, a composer and a PDF (which can also be added later, with Add PDF). Only asks:
    /// adding the piece to a project is up to the page that showed it.
    /// </summary>
    public sealed partial class AddPieceForm : UserControl
    {
        /// <summary>What's been entered.</summary>
        public AddPieceViewModel Piece { get; } = new();

        public AddPieceForm()
        {
            InitializeComponent();
        }

        /// <summary>Shows Add piece over the owner's window: the piece entered, or null if it was cancelled.</summary>
        public static async Task<AddPieceViewModel?> ShowAsync(FrameworkElement owner)
        {
            var form = new AddPieceForm();
            var newPiece = form.Piece;
            var dialog = Dialogs.Create(owner, "Add piece", form, "Add", "Cancel");
            // As when editing a piece, Add waits for a title or a composer.
            dialog.IsPrimaryButtonEnabled = newPiece.IsValid;
            newPiece.PropertyChanged += (_, _) => dialog.IsPrimaryButtonEnabled = newPiece.IsValid;
            // (In case Add is pressed before the property change above has gone through.)
            dialog.PrimaryButtonClick += (_, args) => args.Cancel = !newPiece.IsValid;
            return await dialog.ShowAsync() == ContentDialogResult.Primary ? newPiece : null;
        }

        private async void ChoosePdfButton_Click(object sender, RoutedEventArgs e)
        {
            if (await PickPdfAsync() is string path) Piece.PdfPath = path;
        }

        /// <summary>Asks for a PDF with File Explorer's file picker: its path, or null if none was chosen.</summary>
        public static async Task<string?> PickPdfAsync()
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".pdf");
            picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            // A desktop app's picker needs its window.
            if (App.AppWindow != null)
            {
                InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.AppWindow));
            }
            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
    }
}
