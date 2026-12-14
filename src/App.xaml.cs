using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace Sheet_Music_App
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        public static Window AppWindow { get; private set; }

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App()
        {
            InitializeComponent();
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            var window = new MainWindow();
            AppWindow = window;
            window.Activate();

            // Started to open project files (from File Explorer): Import project on each, one after another. Each
            // opening starts its own copy of the app, even while another copy is running.
            var projectFiles = OpenedFiles();
            if (projectFiles.Count > 0) _ = window.ImportProjectFilesAsync(projectFiles);
        }

        /// <summary>The paths of the files the app was started to open, if it was (none for an ordinary start).</summary>
        private static IReadOnlyList<string> OpenedFiles()
        {
            try
            {
                var activation = Microsoft.Windows.AppLifecycle.AppInstance.GetCurrent().GetActivatedEventArgs();
                if (activation.Kind == Microsoft.Windows.AppLifecycle.ExtendedActivationKind.File
                    && activation.Data is IFileActivatedEventArgs fileActivation)
                {
                    return fileActivation.Files
                        .Select(file => file.Path)
                        .Where(path => !string.IsNullOrEmpty(path))
                        .ToList();
                }
            }
            catch (Exception ex)
            {
                // Then it starts as usual.
                System.Diagnostics.Debug.WriteLine("Couldn't read how the app was started: " + ex);
            }
            return Array.Empty<string>();
        }
    }
}
