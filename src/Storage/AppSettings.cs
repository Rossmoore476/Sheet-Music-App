using System;
using System.Collections.Generic;
using System.IO;
using Sheet_Music_App.Ink;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sheet_Music_App.Storage
{
    /// <summary>
    /// The app's settings, kept in settings.json in the default local folder
    /// (Documents\Sheet Music App) whatever the project save location is, so they are never moved
    /// with the projects. Also works out where projects are saved.
    /// </summary>
    public sealed class AppSettings
    {
        public const string LocalProvider = "Local";
        public const string OneDriveProvider = "OneDrive";

        private const string AppFolderName = "Sheet Music App";
        private const string SettingsFileName = "settings.json";

        private static AppSettings? _current;

        /// <summary>Where projects are saved: <see cref="LocalProvider"/> or <see cref="OneDriveProvider"/>.</summary>
        public string StorageProvider { get; set; } = LocalProvider;

        /// <summary>A folder chosen for local saving, or null for the default (Documents\Sheet Music App).</summary>
        public string? LocalStoragePath { get; set; }

        /// <summary>The ribbon display option on the project page ("AlwaysShow" or "TabsOnly").</summary>
        public string? RibbonDisplayMode { get; set; }

        /// <summary>How the project page lists the pieces: "Details", or cards (null or "Cards").</summary>
        public string? PieceView { get; set; }

        /// <summary>How Home lists the projects: "Cards", or details view (null or "Details").</summary>
        public string? HomeView { get; set; }

        /// <summary>How Home sorts the projects (a HomeSort, such as "NameAToZ"), or null for the most recently opened first.</summary>
        public string? HomeSort { get; set; }

        /// <summary>Which projects Home shows (a HomeFilter, such as "NotEmpty"), or null for all of them.</summary>
        public string? HomeFilter { get; set; }

        /// <summary>How the open project shows its pages (View > Document views): one at a time (null or "SinglePage") or "TwoPages".</summary>
        public string? DocumentView { get; set; }

        /// <summary>Which way the open project's pages scroll (View > Page movement): down (null or "Vertical") or "SideToSide".</summary>
        public string? PageMovement { get; set; }

        /// <summary>Whether the open project has a status bar along the bottom (View > Show > Status bar).</summary>
        public bool ShowStatusBar { get; set; } = true;

        /// <summary>Whether the open project has rulers along the top and left of its pages (View > Show > Ruler).</summary>
        public bool ShowRuler { get; set; }

        /// <summary>Whether those are in centimeters rather than inches (View > Show > Metric ruler).</summary>
        public bool MetricRuler { get; set; }

        /// <summary>Where the navigation is (Settings > Navigation): down the left (null or "Left") or along the "Top".</summary>
        public string? NavigationStyle { get; set; }

        /// <summary>The app's theme (Settings > Theme): "Light", "Dark", or null for Windows' own.</summary>
        public string? Theme { get; set; }

        /// <summary>The pens on the Draw tab, in order, or null for the ones a new user starts with (PenPreset.Defaults).</summary>
        public List<PenPreset>? Pens { get; set; }

        /// <summary>The highlighters on the Draw tab, in order, or null for the ones a new user starts with (PenPreset.DefaultHighlighters).</summary>
        public List<PenPreset>? Highlighters { get; set; }

        /// <summary>The highlighter saved while the Draw tab had only one: read, to be the first of <see cref="Highlighters"/>, and not saved again.</summary>
        public PenPreset? Highlighter { get; set; }

        /// <summary>Whether the eraser rubs out only the ink under it (Erase brush) rather than whole strokes (Erase stroke).</summary>
        public bool EraseWithBrush { get; set; }

        /// <summary>How wide the eraser's brush is (InkEditor.BrushSizes), or null for the usual.</summary>
        public double? EraserBrushSize { get; set; }

        /// <summary>Colors made with More colors ("#RRGGBB"), newest first: the last row of the Draw tab's Colors.</summary>
        public List<string>? CustomColors { get; set; }

        /// <summary>The text styles the user has added to the Text tab, after the ones everyone has (TextStyle.BuiltIn).</summary>
        public List<TextStyle>? TextStyles { get; set; }

        /// <summary>How a new text box looks: as the last one was made to look, or null for the usual.</summary>
        public TextLook? NewTextLook { get; set; }

        /// <summary>Whether a finger draws on the music (Draw > Draw with touch) rather than scrolling it.</summary>
        public bool DrawWithTouch { get; set; }

        /// <summary>Whether changes to the open project are saved by themselves (AutoSave, in the title bar), or only by Save.</summary>
        public bool AutoSave { get; set; } = true;

        /// <summary>The settings, loaded from disk the first time they're needed.</summary>
        public static AppSettings Current => _current ??= Load();

        /// <summary>The default local save folder, which also holds the settings file: Users\&lt;name&gt;\Documents\Sheet Music App.</summary>
        /// <remarks>Built from the user profile rather than the shell's Documents folder, which OneDrive may have redirected.</remarks>
        public static string DefaultLocalRoot
        {
            get
            {
                var userProfile = Environment.GetEnvironmentVariable("USERPROFILE")
                    ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(userProfile, "Documents", AppFolderName);
            }
        }

        /// <summary>The OneDrive save folder (OneDrive\Documents\Sheet Music App), or null if OneDrive isn't set up on this PC.</summary>
        public static string? OneDriveRoot
        {
            get
            {
                var oneDrive = Environment.GetEnvironmentVariable("OneDrive");
                return !string.IsNullOrEmpty(oneDrive) && Directory.Exists(oneDrive)
                    ? Path.Combine(oneDrive, "Documents", AppFolderName)
                    : null;
            }
        }

        private static string SettingsFilePath => Path.Combine(DefaultLocalRoot, SettingsFileName);

        /// <summary>The folder projects are saved in now.</summary>
        [JsonIgnore]
        public string ProjectsRoot => GetProjectsRoot(StorageProvider, LocalStoragePath);

        /// <summary>
        /// The folder projects would be saved in with these settings. OneDrive falls back to the
        /// default local folder if OneDrive isn't set up on this PC.
        /// </summary>
        public static string GetProjectsRoot(string provider, string? localStoragePath)
        {
            if (provider == OneDriveProvider && OneDriveRoot is string oneDriveRoot)
            {
                return oneDriveRoot;
            }
            return string.IsNullOrEmpty(localStoragePath) ? DefaultLocalRoot : localStoragePath;
        }

        /// <summary>Storage for the current project save location.</summary>
        public LocalFolderStorage CreateProjectStorage() => new(ProjectsRoot);

        public static bool IsSameFolder(string a, string b) =>
            string.Equals(
                Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(DefaultLocalRoot);
                var temp = SettingsFilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(this, AppJsonContext.Default.AppSettings));
                File.Move(temp, SettingsFilePath, true);
            }
            catch (Exception ex)
            {
                // Settings just won't persist this time.
                System.Diagnostics.Debug.WriteLine("Couldn't save settings: " + ex);
            }
        }

        private static AppSettings Load()
        {
            try
            {
                if (File.Exists(SettingsFilePath))
                {
                    return JsonSerializer.Deserialize(File.ReadAllText(SettingsFilePath), AppJsonContext.Default.AppSettings) ?? new AppSettings();
                }
            }
            catch (Exception ex)
            {
                // An unreadable file: start from the defaults (and overwrite it on the next save).
                System.Diagnostics.Debug.WriteLine("Couldn't read settings: " + ex);
                return new AppSettings();
            }

            var migrated = MigrateFromPackageSettings();
            migrated.Save();
            return migrated;
        }

        /// <summary>
        /// Earlier versions kept settings in the app package's local settings. Bring them across once.
        /// </summary>
        private static AppSettings MigrateFromPackageSettings()
        {
            var settings = new AppSettings();
            try
            {
                var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
                var provider = values["StorageProvider"] as string;
                var path = values["LocalStoragePath"] as string;

                // Keep the folder projects were actually in. Back then only "Local" with a chosen
                // folder used that folder; anything else, "OneDrive" included (which Settings could
                // select just by being opened), used the default local folder.
                if (provider == LocalProvider && !string.IsNullOrEmpty(path) && !IsSameFolder(path, DefaultLocalRoot))
                {
                    settings.LocalStoragePath = path;
                }

                settings.RibbonDisplayMode = values["RibbonDisplayMode"] as string;
            }
            catch
            {
                // No package settings to bring across.
            }
            return settings;
        }
    }
}
