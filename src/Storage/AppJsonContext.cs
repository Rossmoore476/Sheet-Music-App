using System.Text.Json.Serialization;
using Sheet_Music_App.Models;

namespace Sheet_Music_App.Storage
{
    /// <summary>
    /// How the app's JSON files are read and written (project.json, settings.json, a project file's manifest.json and
    /// project.json), worked out when the app is built rather than by reflection as it runs. Release builds are trimmed,
    /// and .NET turns reflection-based JSON off in a trimmed app: without this, it couldn't read or save a project or its
    /// settings. Every type the app serializes needs to be listed here (the types inside them come with them).
    /// </summary>
    /// <remarks>Indented, as the files have always been written, so they stay easy to read and diff.</remarks>
    [JsonSourceGenerationOptions(WriteIndented = true)]
    [JsonSerializable(typeof(Project))]
    [JsonSerializable(typeof(AppSettings))]
    [JsonSerializable(typeof(ProjectArchive.Manifest))]
    internal sealed partial class AppJsonContext : JsonSerializerContext
    {
    }
}
