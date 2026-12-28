namespace LocalVault.Core.Models;

public enum MediaKind
{
    Image = 0,
    Video = 1,
    LivePhoto = 2
}

public enum ImportItemState
{
    Pending = 0,
    Copying = 1,
    Verified = 2,
    MovedToVault = 3,
    Committed = 4,
    DuplicatePending = 5,
    Failed = 6
}

public enum DuplicateMatchType
{
    ExactSha256 = 0,
    SimilarPerceptual = 1
}

public enum DuplicateDecisionAction
{
    KeepExisting = 0,
    KeepBoth = 1,
    ReplaceExisting = 2
}

public sealed class MediaItem
{
    public long Id { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string? PartialHash { get; set; }
    public string? PerceptualHash { get; set; }
    public string RelativePath { get; set; } = string.Empty;
    public string? LiveVideoRelativePath { get; set; }
    public string? LiveVideoSha256 { get; set; }
    public long? LiveVideoFileSize { get; set; }
    public string? LivePairKey { get; set; }
    public string? ThumbnailRelativePath { get; set; }
    public string OriginalFileName { get; set; } = string.Empty;
    public MediaKind MediaType { get; set; }
    public string Extension { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public long? DurationMs { get; set; }
    public int Orientation { get; set; } = 1;
    public DateTime? DateTakenUtc { get; set; }
    public string DateTakenSource { get; set; } = "unknown";
    public DateTime ImportedAtUtc { get; set; }
    public DateTime? SourceModifiedAtUtc { get; set; }
    public string? CameraMake { get; set; }
    public string? CameraModel { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string? PlaceCountry { get; set; }
    public string? PlaceCity { get; set; }
    public string? Description { get; set; }
    public string? RawTakeoutJson { get; set; }
    public string? TakeoutMatchKey { get; set; }
    public bool WaitingTakeoutMetadata { get; set; }
    public bool IsFavorite { get; set; }
    public bool IsArchived { get; set; }
    public bool IsLocked { get; set; }
    public bool IsDocument { get; set; }
    public string? OcrText { get; set; }
    public DateTime? TrashedAtUtc { get; set; }
}

public sealed class Album
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public int MediaCount { get; set; }
    public string? CoverThumbnailRelativePath { get; set; }
    public bool IsLocked { get; set; }
}

public sealed class ImportJob
{
    public long Id { get; set; }
    public string SourceType { get; set; } = string.Empty; // "folder", "takeout_zip", "drive_scan"
    public string SourcePath { get; set; } = string.Empty;
    public string Status { get; set; } = "running"; // "running", "completed", "paused", "failed"
    public DateTime StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public int TotalFiles { get; set; }
    public int ImportedCount { get; set; }
    public int DuplicateCount { get; set; }
    public int FailedCount { get; set; }
    public int DeferredMetadataMatchedCount { get; set; }
}

public sealed class ImportItemRecord
{
    public long Id { get; set; }
    public long JobId { get; set; }
    public string SourceIdentifier { get; set; } = string.Empty;
    public string? TempPartRelativePath { get; set; }
    public string? TargetRelativePath { get; set; }
    public string? Sha256 { get; set; }
    public ImportItemState State { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

public sealed class DuplicateCandidate
{
    public long Id { get; set; }
    public long ExistingMediaId { get; set; }
    public string IncomingOriginalName { get; set; } = string.Empty;
    public string IncomingSourceDisplay { get; set; } = string.Empty;
    public string IncomingSha256 { get; set; } = string.Empty;
    public long IncomingFileSize { get; set; }
    public int IncomingWidth { get; set; }
    public int IncomingHeight { get; set; }
    public DateTime? IncomingDateTakenUtc { get; set; }
    public string? StagingRelativePath { get; set; }
    public string? IncomingAlbumName { get; set; }
    public string? IncomingRawTakeoutJson { get; set; }
    public DuplicateMatchType MatchType { get; set; }
    public double SimilarityPercent { get; set; }
    public DateTime DetectedAtUtc { get; set; }
    public string Status { get; set; } = "pending"; // "pending", "resolved"

    // Populate thêm thông tin ảnh cũ để hiển thị cạnh nhau trên UI
    public MediaItem? ExistingMedia { get; set; }
}

public sealed class PendingTakeoutMetadata
{
    public long Id { get; set; }
    public string MatchKey { get; set; } = string.Empty;
    public string OriginalTitle { get; set; } = string.Empty;
    public string? AlbumName { get; set; }
    public string RawJson { get; set; } = string.Empty;
    public DateTime? PhotoTakenTimeUtc { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string? Description { get; set; }
    public bool IsFavorite { get; set; }
    public bool IsArchived { get; set; }
    public bool IsTrashed { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class ImportReport
{
    public long JobId { get; set; }
    public int TotalSourceMediaFiles { get; set; }
    public int ImportedCount { get; set; }
    public int DuplicatePendingCount { get; set; }
    public int DeferredMetadataStoredCount { get; set; }
    public int DeferredMetadataMatchedCount { get; set; }
    public int AmbiguousMetadataCount { get; set; }
    public int MalformedMetadataCount { get; set; }
    public int SkippedUnsupportedCount { get; set; }
    public int RejectedInvalidCount { get; set; }
    public int FailedCount { get; set; }
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
    public bool IsFullyVerifiedWithoutErrors => FailedCount == 0 && RejectedInvalidCount == 0 && MalformedMetadataCount == 0 && SkippedUnsupportedCount == 0 && AmbiguousMetadataCount == 0 && Errors.Count == 0;
}

public sealed class RecoveryReport
{
    public int DeletedTempPartFiles { get; set; }
    public int RecoveredOrphanedRecords { get; set; }
    public int InterruptedJobsMarked { get; set; }
    public List<string> Notes { get; } = new();
}

public sealed class VaultStorageStats
{
    public string DriveRoot { get; set; } = string.Empty;
    public string DriveFormat { get; set; } = string.Empty;
    public DriveType DriveType { get; set; } = DriveType.Unknown;
    public bool IsDriveReady { get; set; }
    public long DriveTotalBytes { get; set; }
    public long DriveFreeBytes { get; set; }
    public long MediaBytes { get; set; }
    public long PhotoBytes { get; set; }
    public long VideoBytes { get; set; }
    public long LivePhotoBytes { get; set; }
    public long TrashBytes { get; set; }
    public long AppBytes { get; set; }
    public long OtherDriveBytes { get; set; }
    public long ThumbnailBytes { get; set; }
    public long StagingBytes { get; set; }
    public long DatabaseBytes { get; set; }
    public int TotalActiveMediaCount { get; set; }
    public int ImageCount { get; set; }
    public int VideoCount { get; set; }
    public int LivePhotoCount { get; set; }
    public int PendingDuplicateCount { get; set; }
    public int PendingDuplicateGroupCount { get; set; }
    public int TrashCount { get; set; }
    public int AlbumCount { get; set; }
}

public sealed class PersonGroup
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public long? CoverFaceId { get; set; }
    public string? CoverAvatarRelativePath { get; set; }
    public bool IsHidden { get; set; }
    public int DemotedOrder { get; set; }
    public bool IsDemoted => DemotedOrder > 0;
    public int MediaCount { get; set; }
    public int FaceCount { get; set; }
    public DateTime CreatedAtUtc { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"Người #{Id}" : Name;
}

public sealed class MediaFaceRecord
{
    public long Id { get; set; }
    public long MediaId { get; set; }
    public long? PersonId { get; set; }
    public float BboxX { get; set; }
    public float BboxY { get; set; }
    public float BboxW { get; set; }
    public float BboxH { get; set; }
    public float Confidence { get; set; }
    public float[] Embedding { get; set; } = Array.Empty<float>();
    public string? AvatarRelativePath { get; set; }
    public bool IsManualOverride { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class MediaPetRecord
{
    public long Id { get; set; }
    public long MediaId { get; set; }
    public string PetKind { get; set; } = string.Empty; // "dog", "cat", "bird", "horse", "other"
    public float Confidence { get; set; }
    public float BboxX { get; set; }
    public float BboxY { get; set; }
    public float BboxW { get; set; }
    public float BboxH { get; set; }
    public bool IsDismissed { get; set; }
    public DateTime CreatedAtUtc { get; set; }
}

public sealed class PetCategorySummary
{
    public string PetKind { get; set; } = string.Empty;
    public int MediaCount { get; set; }
    public string? CoverThumbnailRelativePath { get; set; }
}

public sealed class PlaceGroup
{
    public string PlaceKey { get; set; } = string.Empty; // place_city hoặc "__unknown_gps__"
    public string DisplayName { get; set; } = string.Empty;
    public string? Country { get; set; }
    public int MediaCount { get; set; }
    public string? CoverThumbnailRelativePath { get; set; }
}
