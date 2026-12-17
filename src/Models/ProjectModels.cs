using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Sheet_Music_App.Models
{
    public class Project
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public DateTime Created { get; set; } = DateTime.UtcNow;
        public DateTime LastModified { get; set; } = DateTime.UtcNow;
        /// <summary>When the project was last opened (its music shown), or null if it never has been.</summary>
        public DateTime? LastOpened { get; set; }
        public List<Piece> Pieces { get; set; } = new List<Piece>();
        /// <summary>Whether the project's music is copyrighted or free to share, as the user says (Copyright details).</summary>
        public CopyrightLevel CopyrightLevel { get; set; }
        /// <summary>The user's notes on the copyright: who holds it, the licence, where the music came from. Empty if none.</summary>
        public string CopyrightDescription { get; set; } = string.Empty;
        public StorageInfo Storage { get; set; } = new StorageInfo();
        public int Version { get; set; } = 1;

        /// <summary>
        /// Whether opening the project would show anything: a piece that isn't hidden has a PDF. (A method, so it
        /// isn't saved with the project.)
        /// </summary>
        public bool HasMusicToShow() => Pieces.Any(p => !p.IsHidden && p.Pdfs?.Count > 0);
    }

    /// <summary>
    /// A project's copyright, as the user sets it in Copyright details. Saved by name (so project.json reads
    /// "PublicDomain", and the order can change); projects saved before it existed are <see cref="NotSet"/>.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum CopyrightLevel
    {
        NotSet,
        PublicDomain,
        /// <summary>Copyrighted, but free to share under a licence such as Creative Commons.</summary>
        OpenlyLicensed,
        Copyrighted,
    }

    public class Piece
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Title { get; set; } = string.Empty;
        public string Composer { get; set; } = string.Empty;
        public List<PdfDocument> Pdfs { get; set; } = new List<PdfDocument>();
        /// <summary>Hidden pieces stay in the project but aren't shown when it's opened or presented.</summary>
        public bool IsHidden { get; set; }
    }

    public class PdfDocument
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string FileName { get; set; } = string.Empty; // stored file name in project folder
        /// <summary>
        /// How many pages the PDF has, so the project page can show page counts before it has opened any PDF. 0 when
        /// not known yet (projects saved before this was kept); the project page fills it in when it renders the preview.
        /// </summary>
        public int PageCount { get; set; }
        /// <summary>
        /// The pages shown when the project is opened or presented, like "1-4, 7" (see <see cref="PageRanges"/>),
        /// or null for all of them.
        /// </summary>
        public string? PageRange { get; set; }
        /// <summary>
        /// Where the piece card's preview of the first page shown starts (Adjust preview), as a fraction of the page's
        /// height from its top, or null for the top.
        /// </summary>
        public double? PreviewTop { get; set; }
    }

    public class StorageInfo
    {
        public string Provider { get; set; } = "Local"; // "Local" or "OneDrive"
        public string Path { get; set; } = string.Empty; // user-chosen root path for project storage
    }

    public class ProjectSummary
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public DateTime LastModified { get; set; }
        /// <summary>When it was last opened (in the project view), or null if it never has been.</summary>
        public DateTime? LastOpened { get; set; }
        public string Provider { get; set; } = string.Empty;
        public string Location { get; set; } = string.Empty;
    }

    public class AnnotationMetadata
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public int PageNumber { get; set; }
        public DateTime Created { get; set; } = DateTime.UtcNow;
        public DateTime Modified { get; set; } = DateTime.UtcNow;
        public string Author { get; set; } = string.Empty;
    }
}
