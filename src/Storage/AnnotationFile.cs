using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Sheet_Music_App.Ink;

namespace Sheet_Music_App.Storage
{
    /// <summary>
    /// A PDF's annotations.json: the text boxes on its pages, as their words and settings, so they stay editable. (Ink is
    /// in files of its own.) What a later version adds is kept when this one saves (the Extra properties).
    /// </summary>
    public sealed class AnnotationFile
    {
        public const string FileName = "annotations.json";

        // Text is tiny; one this big isn't one the app wrote.
        internal const long MaxLength = 16 * 1024 * 1024;

        public int FormatVersion { get; set; } = 1;
        public List<AnnotationFilePage> Pages { get; set; } = new();

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }

        /// <summary>Whether there's nothing in it worth a file.</summary>
        [JsonIgnore]
        public bool IsEmpty => Extra == null && Pages.All(p => p.IsEmpty);

        /// <summary>Reads one, or null if there isn't one. Throws if it can't be read.</summary>
        public static AnnotationFile? Read(string path)
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            if (info.Length > MaxLength) throw new InvalidDataException("The file is too big.");
            using var stream = info.OpenRead();
            var file = JsonSerializer.Deserialize(stream, AnnotationJsonContext.Default.AnnotationFile) ?? new AnnotationFile();
            file.Pages = (file.Pages ?? new()).Where(p => p != null && p.Page >= 0).ToList();
            foreach (var page in file.Pages)
            {
                page.TextBoxes = (page.TextBoxes ?? new()).Where(b => b != null && !string.IsNullOrWhiteSpace(b.Text)).Select(b => b.Normalized()).DistinctBy(b => b.Id).ToList();
            }
            return file;
        }

        /// <summary>As <see cref="Read"/>, but null if it can't be read either.</summary>
        public static AnnotationFile? TryRead(string path)
        {
            try
            {
                return Read(path);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                System.Diagnostics.Debug.WriteLine($"Couldn't read {path}: {ex}");
                return null;
            }
        }
    }

    public sealed class AnnotationFilePage
    {
        /// <summary>From 0, in the whole PDF.</summary>
        public int Page { get; set; }
        public List<TextBoxItem> TextBoxes { get; set; } = new();

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? Extra { get; set; }

        [JsonIgnore]
        public bool IsEmpty => TextBoxes.Count == 0 && Extra == null;
    }

    /// <summary>As <see cref="AppJsonContext"/>, for annotations.json, which has its names in camel case.</summary>
    [JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(AnnotationFile))]
    internal sealed partial class AnnotationJsonContext : JsonSerializerContext
    {
    }
}
