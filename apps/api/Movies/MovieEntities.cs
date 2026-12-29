using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Taslim.Api.Contracts;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Ai;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public static class MovieProjectModes
{
    public const string Quick = "Quick";
    public const string Full = "Full";
}

public static class MovieProjectStatuses
{
    public const string Draft = "Draft";
    public const string Active = "Active";
    public const string Archived = "Archived";
}

public static class MovieProductionStatuses
{
    public const string Draft = "Draft";
    public const string InDevelopment = "InDevelopment";
    public const string PreProduction = "PreProduction";
    public const string Production = "Production";
    public const string PostProduction = "PostProduction";
    public const string Locked = "Locked";
    public const string Completed = "Completed";
    public const string Archived = "Archived";
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Draft, InDevelopment, PreProduction, Production, PostProduction, Locked, Completed, Archived,
    };
}

public static class MovieQualityLevels
{
    public const string Fast = "Fast";
    public const string Standard = "Standard";
    public const string Cinematic = "Cinematic";
    public const string Studio = "Studio";
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Fast, Standard, Cinematic, Studio,
    };
}

public static class MovieHierarchyStatuses
{
    public const string Planned = "Planned";
    public const string InProgress = "InProgress";
    public const string Approved = "Approved";
    public const string Archived = "Archived";
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Planned, InProgress, Approved, Archived,
    };
}

public static class MovieShotStatuses
{
    public const string Planned = "Planned";
    public const string InProgress = "InProgress";
    public const string ReadyForReview = "ReadyForReview";
    public const string Approved = "Approved";
    public const string Archived = "Archived";
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Planned, InProgress, ReadyForReview, Approved, Archived,
    };
}

public static class MovieTakeStatuses
{
    public const string Planned = "Planned";
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
    public const string Selected = "Selected";
    public const string Superseded = "Superseded";
    public const string LegacyDraft = "Draft";
    public const string LegacyGenerating = "Generating";
    public const string LegacyReady = "Ready";
    public const string LegacyArchived = "Archived";
    public const string Draft = Planned;
    public const string Generating = Queued;
    public const string Ready = Succeeded;
    public const string ReviewRequired = "ReviewRequired";
    public const string Rejected = "Rejected";
    public const string Approved = "Approved";
    public const string Archived = Superseded;
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Planned, Queued, Running, Succeeded, Failed, Cancelled, Selected, Superseded,
        ReviewRequired, Rejected, Approved, LegacyDraft, LegacyGenerating, LegacyReady, LegacyArchived,
    };
}

public static class MovieTakeLifecycle
{
    public static bool IsTerminal(string status) => status is MovieTakeStatuses.Succeeded or MovieTakeStatuses.Failed or MovieTakeStatuses.Cancelled or MovieTakeStatuses.Selected or MovieTakeStatuses.Superseded or MovieTakeStatuses.Approved or MovieTakeStatuses.Rejected;

    public static bool HasPublishedAsset(Guid? assetId, Guid? storedFileId) => assetId.HasValue && storedFileId.HasValue;

    public static bool CanTransition(string from, string to)
    {
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return true;
        return from switch
        {
            MovieTakeStatuses.Planned => to is MovieTakeStatuses.Queued or MovieTakeStatuses.Cancelled,
            MovieTakeStatuses.LegacyDraft => to is MovieTakeStatuses.Queued or MovieTakeStatuses.Cancelled,
            MovieTakeStatuses.Queued => to is MovieTakeStatuses.Running or MovieTakeStatuses.Failed or MovieTakeStatuses.Cancelled,
            MovieTakeStatuses.LegacyGenerating => to is MovieTakeStatuses.Running or MovieTakeStatuses.Failed or MovieTakeStatuses.Cancelled,
            MovieTakeStatuses.Running => to is MovieTakeStatuses.Succeeded or MovieTakeStatuses.Failed or MovieTakeStatuses.Cancelled,
            MovieTakeStatuses.Succeeded => to is MovieTakeStatuses.Approved or MovieTakeStatuses.Selected or MovieTakeStatuses.Superseded or MovieTakeStatuses.ReviewRequired,
            MovieTakeStatuses.LegacyReady => to is MovieTakeStatuses.Approved or MovieTakeStatuses.Selected or MovieTakeStatuses.Superseded or MovieTakeStatuses.ReviewRequired,
            MovieTakeStatuses.Approved => to is MovieTakeStatuses.Selected or MovieTakeStatuses.Superseded or MovieTakeStatuses.Rejected or MovieTakeStatuses.ReviewRequired,
            MovieTakeStatuses.Selected => to is MovieTakeStatuses.Superseded or MovieTakeStatuses.ReviewRequired,
            MovieTakeStatuses.ReviewRequired => to is MovieTakeStatuses.Approved or MovieTakeStatuses.Superseded,
            _ => false,
        };
    }
}

public static class MovieApprovalDecisions
{
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
}

public static class MovieClipStatuses
{
    public const string Planned = "Planned";
    public const string Queued = "Queued";
    public const string Generating = "Generating";
    public const string Ready = "Ready";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
}

public static class MovieAssemblyStatuses
{
    public const string Planned = "Planned";
    public const string Queued = "Queued";
    public const string Assembling = "Assembling";
    public const string Ready = "Ready";
    public const string Failed = "Failed";
    public const string Cancelled = "Cancelled";
}

public static class MovieGuideSectionTypes
{
    public const string StoryBible = "story_bible";
    public const string CharacterBibleReferences = "character_bible_references";
    public const string WorldBibleReferences = "world_bible_references";
    public const string VisualBible = "visual_bible";
    public const string CinematographyBible = "cinematography_bible";
    public const string AudioBible = "audio_bible";
    public const string ContinuityBible = "continuity_bible";
    public static readonly IReadOnlyList<string> All =
    [
        StoryBible, CharacterBibleReferences, WorldBibleReferences, VisualBible,
        CinematographyBible, AudioBible, ContinuityBible,
    ];
}

public static class MovieGuideRevisionStatuses
{
    public const string Draft = "Draft";
    public const string Locked = "Locked";
}

public static class MovieWorldEntityTypes
{
    public const string Location = "location";
    public const string Set = "set";
    public const string Prop = "prop";
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Location, Set, Prop };
}

public static class MovieWorldReferenceKinds
{
    public const string Moodboard = "moodboard";
    public const string Location = "location";
    public const string Set = "set";
    public const string Prop = "prop";
    public const string Continuity = "continuity";
    public const string Other = "other";
}

public static class MovieWorldScopes
{
    public const string Project = "project";
    public const string Scene = "scene";
    public const string Shot = "shot";
    public const string Location = "location";
    public const string Set = "set";
    public const string Prop = "prop";
}

public static class MovieContinuityLockStrengths
{
    public const string Soft = "soft";
    public const string Hard = "hard";
}

public sealed class MovieProject
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid CreatedByUserId { get; set; }
    public string Mode { get; set; } = MovieProjectModes.Full;
    public string Status { get; set; } = MovieProjectStatuses.Draft;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public string AspectRatio { get; set; } = "16:9";
    public string Style { get; set; } = "cinematic";
    public string Language { get; set; } = LanguageCodes.English;
    public string? AdditionalInstructions { get; set; }
    public string ProductionStatus { get; set; } = MovieProductionStatuses.Draft;
    public string QualityLevel { get; set; } = MovieQualityLevels.Standard;
    public string? OutputSettingsJson { get; set; }
    public bool AutoDirectorEnabled { get; set; }
    public DateTime? StatusChangedAt { get; set; }
    public Guid? StatusChangedByUserId { get; set; }
    public DateTime? ArchivedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public Workspace Workspace { get; set; } = null!;
    public Project? Project { get; set; }
    public ApplicationUser CreatedByUser { get; set; } = null!;
    public MovieContinuityGuide Guide { get; set; } = null!;
    public ICollection<MovieScene> Scenes { get; set; } = [];
    public ICollection<MovieAct> Acts { get; set; } = [];
    public ICollection<MovieCharacter> Characters { get; set; } = [];
    public ICollection<MovieLocation> Locations { get; set; } = [];
    public ICollection<MovieSet> Sets { get; set; } = [];
    public ICollection<MovieProp> Props { get; set; } = [];
    public ICollection<MoviePropBible> PropBibles { get; set; } = [];
    public ICollection<MovieWorldReference> WorldReferences { get; set; } = [];
    public ICollection<MovieContinuityFact> ContinuityFacts { get; set; } = [];
    public ICollection<MovieContinuityLock> ContinuityLocks { get; set; } = [];
    public ICollection<MovieWorldUsage> WorldUsages { get; set; } = [];
    public ICollection<MovieClip> Clips { get; set; } = [];
    public ICollection<MovieAssembly> Assemblies { get; set; } = [];
    public ICollection<MovieSoundtrackCue> SoundtrackCues { get; set; } = [];
    public ICollection<MovieCaptionTrack> CaptionTracks { get; set; } = [];
    public ICollection<MovieTeamMember> TeamMembers { get; set; } = [];
    public ICollection<MovieComment> Comments { get; set; } = [];
    public ICollection<MovieReview> Reviews { get; set; } = [];
    public ICollection<MovieProductionAssignment> Assignments { get; set; } = [];
    public ICollection<MovieProductionCredit> Credits { get; set; } = [];
}

public sealed class MovieContinuityGuide
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public string VisualLanguage { get; set; } = string.Empty;
    public string CameraLanguage { get; set; } = string.Empty;
    public string ColorAndLighting { get; set; } = string.Empty;
    public string SoundAndNarration { get; set; } = string.Empty;
    public string ContinuityRules { get; set; } = string.Empty;
    public string? ReferenceAssetIdsJson { get; set; }
    public string? CinematographyIntent { get; set; }
    public string? CinematographyBibleReferencesJson { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public int CurrentRevisionNumber { get; set; } = 1;
    public int? LockedRevisionNumber { get; set; }
    public DateTime? LockedAt { get; set; }
    public Guid? LockedByUserId { get; set; }
    public ICollection<MovieGuideRevision> Revisions { get; set; } = [];
}

public sealed class MovieGuideRevision
{
    public Guid Id { get; set; }
    public Guid MovieContinuityGuideId { get; set; }
    public int RevisionNumber { get; set; }
    public string Status { get; set; } = MovieGuideRevisionStatuses.Draft;
    public string StoryBibleJson { get; set; } = "{}";
    public string CharacterBibleReferencesJson { get; set; } = "[]";
    public string WorldBibleReferencesJson { get; set; } = "[]";
    public string VisualBibleJson { get; set; } = "{}";
    public string CinematographyBibleJson { get; set; } = "{}";
    public string AudioBibleJson { get; set; } = "{}";
    public string ContinuityBibleJson { get; set; } = "{}";
    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LockedAt { get; set; }
    public Guid? LockedByUserId { get; set; }
    public MovieContinuityGuide Guide { get; set; } = null!;
    public ApplicationUser CreatedByUser { get; set; } = null!;
    public ApplicationUser? LockedByUser { get; set; }
}

public sealed class MovieScene
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public Guid? MovieSequenceId { get; set; }
    public int Sequence { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public int? DurationSeconds { get; set; }
    public string? ContinuityNotes { get; set; }
    public string? Narration { get; set; }
    public string? Dialogue { get; set; }
    public string Status { get; set; } = MovieHierarchyStatuses.Planned;
    public DateTime? ArchivedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public MovieSequence? MovieSequence { get; set; }
    public ICollection<MovieShot> Shots { get; set; } = [];
    public ICollection<MovieClip> Clips { get; set; } = [];
    public ICollection<MovieSoundtrackCue> SoundtrackCues { get; set; } = [];
}

public sealed class MovieCharacter
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Role { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? Appearance { get; set; }
    public string? PhysicalDescription { get; set; }
    public string? Wardrobe { get; set; }
    public string? VoiceReference { get; set; }
    public string? CastVoiceId { get; set; }
    public string? SpeechLanguage { get; set; }
    public string? SpeechDialect { get; set; }
    public string? PersonalityAndStoryNotes { get; set; }
    public string? VoiceAndPerformance { get; set; }
    public string? ContinuityNotes { get; set; }
    public Guid? ReferenceAssetId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public Asset? ReferenceAsset { get; set; }
    public ICollection<MovieCharacterState> States { get; set; } = [];
    public ICollection<MovieCharacterReferenceAsset> ReferenceAssets { get; set; } = [];
    public ICollection<MovieCharacterRelationship> Relationships { get; set; } = [];
    public ICollection<MovieCharacterContinuityLock> ContinuityLocks { get; set; } = [];
    public MovieCharacterProductionSheet? ProductionSheet { get; set; }
}

public sealed class MovieCharacterState
{
    public Guid Id { get; set; }
    public Guid MovieCharacterId { get; set; }
    public string Key { get; set; } = string.Empty;
    public string? Label { get; set; }
    public string? Wardrobe { get; set; }
    public string? AgeOrTimeState { get; set; }
    public string? Appearance { get; set; }
    public string? InjuryOrCondition { get; set; }
    public string? LocationOrStoryState { get; set; }
    public string? ContinuityNotes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieCharacter Character { get; set; } = null!;
    public ICollection<MovieCharacterContinuityLock> ContinuityLocks { get; set; } = [];
}

public sealed class MovieCharacterReferenceAsset
{
    public Guid MovieCharacterId { get; set; }
    public Guid AssetId { get; set; }
    public string? Label { get; set; }
    public int SortOrder { get; set; }
    public DateTime CreatedAt { get; set; }
    public MovieCharacter Character { get; set; } = null!;
    public Asset Asset { get; set; } = null!;
}

public sealed class MovieCharacterRelationship
{
    public Guid Id { get; set; }
    public Guid MovieCharacterId { get; set; }
    public Guid RelatedCharacterId { get; set; }
    public string RelationshipType { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieCharacter Character { get; set; } = null!;
    public MovieCharacter RelatedCharacter { get; set; } = null!;
}

public sealed class MovieCharacterContinuityLock
{
    public Guid Id { get; set; }
    public Guid MovieCharacterId { get; set; }
    public Guid? MovieCharacterStateId { get; set; }
    public string FieldKey { get; set; } = string.Empty;
    public string LockedValue { get; set; } = string.Empty;
    public Guid ApprovedByUserId { get; set; }
    public DateTime ApprovedAt { get; set; }
    public MovieCharacter Character { get; set; } = null!;
    public MovieCharacterState? CharacterState { get; set; }
    public ApplicationUser ApprovedByUser { get; set; } = null!;
}

public sealed class MovieLocation
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? VisualContinuityNotes { get; set; }
    public Guid? ReferenceAssetId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public Asset? ReferenceAsset { get; set; }
    public MovieLocationGeographySheet? GeographySheet { get; set; }
}

public sealed class MovieLocationGeographySheet
{
    public Guid Id { get; set; }
    public Guid MovieLocationId { get; set; }
    public int VersionNumber { get; set; } = 1;
    public string Status { get; set; } = MovieLocationGeographySheetStatuses.Draft;
    public Guid? EstablishingReferenceAssetId { get; set; }
    public string? EstablishingReferenceNotes { get; set; }
    public Guid? WideThreeQuarterReferenceAssetId { get; set; }
    public string? WideThreeQuarterReferenceNotes { get; set; }
    public string EntrancesExitsJson { get; set; } = "[]";
    public string WindowsJson { get; set; } = "[]";
    public string PathsJson { get; set; } = "[]";
    public string MajorObjectsJson { get; set; } = "[]";
    public string LightSourcesJson { get; set; } = "[]";
    public string OrientationAnchorsJson { get; set; } = "[]";
    public int GuideRevisionNumber { get; set; }
    public string? WorldBibleJson { get; set; }
    public string? VisualBibleJson { get; set; }
    public string? ContinuitySnapshotHash { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public MovieLocation Location { get; set; } = null!;
    public Asset? EstablishingReferenceAsset { get; set; }
    public Asset? WideThreeQuarterReferenceAsset { get; set; }
    public ApplicationUser? ApprovedByUser { get; set; }
    public ICollection<MovieLocationGeographyVariant> Variants { get; set; } = [];
}

public sealed class MovieLocationGeographyVariant
{
    public Guid Id { get; set; }
    public Guid MovieLocationGeographySheetId { get; set; }
    public int VersionNumber { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Status { get; set; } = MovieLocationGeographyVariantStatuses.Draft;
    public string? Description { get; set; }
    public string? TimeOfDay { get; set; }
    public string? Weather { get; set; }
    public string? Lighting { get; set; }
    public string? ColorPalette { get; set; }
    public Guid? ReferenceAssetId { get; set; }
    public string? ContinuityNotes { get; set; }
    public int GuideRevisionNumber { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public Guid? ApprovedByUserId { get; set; }
    public MovieLocationGeographySheet Sheet { get; set; } = null!;
    public Asset? ReferenceAsset { get; set; }
    public ApplicationUser? ApprovedByUser { get; set; }
}

public sealed class MovieSet
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public Guid? MovieLocationId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string EnvironmentType { get; set; } = "practical";
    public string? VisualDescription { get; set; }
    public string? TimeOfDay { get; set; }
    public string? Weather { get; set; }
    public string? ContinuityNotes { get; set; }
    public Guid? ReferenceAssetId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public MovieLocation? MovieLocation { get; set; }
    public Asset? ReferenceAsset { get; set; }
    public ICollection<MovieSetVariation> Variations { get; set; } = [];
}

public sealed class MovieSetVariation
{
    public Guid Id { get; set; }
    public Guid MovieSetId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? VisualDescription { get; set; }
    public string? TimeOfDay { get; set; }
    public string? Weather { get; set; }
    public string? Lighting { get; set; }
    public string? ContinuityNotes { get; set; }
    public Guid? ReferenceAssetId { get; set; }
    public bool IsDefault { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieSet MovieSet { get; set; } = null!;
    public Asset? ReferenceAsset { get; set; }
}

public sealed class MovieProp
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? Category { get; set; }
    public string? ContinuityNotes { get; set; }
    public Guid? ReferenceAssetId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public Asset? ReferenceAsset { get; set; }
    public MoviePropBible? PropBible { get; set; }
}

public sealed class MovieWorldReference
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = MovieWorldReferenceKinds.Other;
    public string? Description { get; set; }
    public string? TagsJson { get; set; }
    public Guid? AssetId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public Asset? Asset { get; set; }
    public ICollection<MovieWorldReferenceLink> Links { get; set; } = [];
}

public sealed class MovieWorldReferenceLink
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public Guid MovieWorldReferenceId { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public string? Role { get; set; }
    public DateTime CreatedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public MovieWorldReference Reference { get; set; } = null!;
}

public sealed class MovieWorldUsage
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public Guid MovieSceneId { get; set; }
    public Guid? MovieShotId { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public string? Role { get; set; }
    public DateTime CreatedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public MovieScene MovieScene { get; set; } = null!;
    public MovieShot? MovieShot { get; set; }
}

public sealed class MovieContinuityFact
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public string ScopeType { get; set; } = MovieWorldScopes.Project;
    public Guid? ScopeId { get; set; }
    public string FactKey { get; set; } = string.Empty;
    public string FactValue { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
}

public sealed class MovieContinuityLock
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public string EntityType { get; set; } = MovieWorldScopes.Project;
    public Guid? EntityId { get; set; }
    public string FieldName { get; set; } = string.Empty;
    public string LockedValue { get; set; } = string.Empty;
    public string Strength { get; set; } = MovieContinuityLockStrengths.Hard;
    public string? Reason { get; set; }
    public Guid CreatedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ReleasedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public ApplicationUser CreatedByUser { get; set; } = null!;
}

public sealed class MovieShot
{
    public string? NativeSpeechApproval { get; set; }
    public const int MaxTitleLength = 80;
    public string? Title { get; set; }
    public Guid Id { get; set; }
    public Guid MovieSceneId { get; set; }
    public Guid? SelectedTakeId { get; set; }
    public Guid? FinalTakeId { get; set; }
    public Guid? SelectedKeyframeVersionId { get; set; }
    public int Sequence { get; set; }
    public string ProductionStage { get; set; } = MovieProductionStages.ShotPlan;
    public string Description { get; set; } = string.Empty;
    public string? Purpose { get; set; }
    public string? Subjects { get; set; }
    public string? SubjectCharacterIdsJson { get; set; }
    public string? LocationSet { get; set; }
    public string? NarrativeImportance { get; set; }
    public string? ProductionComplexityJson { get; set; }
    public string? QualityRequirementsJson { get; set; }
    public string? ContinuitySensitivity { get; set; }
    public string? UpscaleSuitability { get; set; }
    public string? TargetOutputRequirementsJson { get; set; }
    public string? ProductionRequirements { get; set; }
    public string? ContinuityReferences { get; set; }
    public string? CameraAndFraming { get; set; }
    public string? CameraMotion { get; set; }
    public string? ScreenDirectionJson { get; set; }
    public string? CinematographyJson { get; set; }
    public int? DurationSeconds { get; set; }
    public string? Narration { get; set; }
    public string? Dialogue { get; set; }
    public string? VisualContinuityNotes { get; set; }
    public string? ImportanceOverride { get; set; }
    public string Status { get; set; } = MovieShotStatuses.Planned;
    public DateTime? ArchivedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieScene Scene { get; set; } = null!;
    public MovieTake? SelectedTake { get; set; }
    public MovieTake? FinalTake { get; set; }
    public MovieProductionVersion? SelectedKeyframeVersion { get; set; }
    public ICollection<MovieTake> Takes { get; set; } = [];
    public ICollection<MovieClip> Clips { get; set; } = [];
    public ICollection<MovieProductionVersion> ProductionVersions { get; set; } = [];
    public ICollection<MovieProductionStageTransition> ProductionTransitions { get; set; } = [];
    public ICollection<MovieRegenerationRequest> RegenerationRequests { get; set; } = [];
    public ICollection<MovieProductionComplexityAssessment> ProductionComplexityAssessments { get; set; } = [];
}

public sealed class MovieClip
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public Guid? MovieSceneId { get; set; }
    public Guid? MovieShotId { get; set; }
    public Guid? GenerationJobId { get; set; }
    public Guid? IdempotencyUserId { get; set; }
    public string? IdempotencyKey { get; set; }
    public string? PendingGenerationJobJson { get; set; }
    public Guid? AssetId { get; set; }
    public Guid? StoredFileId { get; set; }
    public string Status { get; set; } = MovieClipStatuses.Planned;
    public string? ProviderKey { get; set; }
    public string? ProviderClipId { get; set; }
    public int? DurationSeconds { get; set; }
    public string? MetadataJson { get; set; }
    public string? ContinuitySnapshotJson { get; set; }
    public Guid? ContinuitySnapshotId { get; set; }
    public int? ContinuitySnapshotVersion { get; set; }
    public string? ContinuitySnapshotHash { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public MovieScene? MovieScene { get; set; }
    public MovieShot? MovieShot { get; set; }
    public GenerationJob? GenerationJob { get; set; }
    public Asset? Asset { get; set; }
    public StoredFile? StoredFile { get; set; }
    public ICollection<MovieDialogueLine> DialogueLines { get; set; } = [];
}

public sealed class MovieAssembly
{
    public Guid Id { get; set; }
    public Guid MovieProjectId { get; set; }
    public Guid? GenerationJobId { get; set; }
    public Guid? AssetId { get; set; }
    public string Status { get; set; } = MovieAssemblyStatuses.Planned;
    public string OutputFormat { get; set; } = "mp4";
    public string ResolutionProfile { get; set; } = MovieFinalAssemblyProfiles.Uhd4K;
    public int OutputWidth { get; set; }
    public int OutputHeight { get; set; }
    public string TimelineJson { get; set; } = "[]";
    public string AudioMixJson { get; set; } = "[]";
    public string CaptionsJson { get; set; } = "{}";
    public string? IdempotencyKey { get; set; }
    public string? RequestFingerprint { get; set; }
    public string? ProvenanceJson { get; set; }
    public string? CheckpointJson { get; set; }
    public int AttemptCount { get; set; }
    public int ProgressPercent { get; set; }
    public string QcStatus { get; set; } = MovieFinalAssemblyQcStatuses.NotRun;
    public string? QcResultJson { get; set; }
    public string? LastErrorCode { get; set; }
    public string? MetadataJson { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public Guid? RequestedByUserId { get; set; }
    public MovieProject MovieProject { get; set; } = null!;
    public GenerationJob? GenerationJob { get; set; }
    public Asset? Asset { get; set; }
    public ICollection<MovieCaptionTrack> CaptionTracks { get; set; } = [];
    public ApplicationUser RequestedByUser { get; set; } = null!;
}

public enum MovieVideoProviderJobStatus
{
    Submitted,
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

public sealed record MovieVideoGenerationRequest(
    string Operation,
    Guid GenerationJobId,
    Guid MovieProjectId,
    Guid MovieClipId,
    Guid? MovieSceneId,
    Guid? MovieShotId,
    string Description,
    int DurationSeconds,
    string AspectRatio,
    string Style,
    string Language,
    string? AdditionalInstructions,
    string? ContinuityGuideJson,
    string? SceneJson,
    string? ShotJson,
    string? SourceImageUri = null,
    string? ContinuationProviderJobId = null,
    string? WorldContextJson = null,
    string? ReferencePackageJson = null,
    string? SourceResolution = null,
    string? MasterResolution = null,
    string? ProcessingPath = null,
    bool UpscalingRequested = false,
    string? FirstFrameImageUri = null,
    string? LastFrameImageUri = null,
    IReadOnlyList<MovieVideoReferenceImage>? ReferenceImages = null,
    // Preserve the priced request intent at the provider-neutral boundary.
    // Adapters must still validate supported resolutions and quality levels.
    string? TargetResolution = null,
    string? QualityTier = null,
    // A separate character snapshot avoids replacing the movie's visual guide.
    string? CharacterContinuityJson = null,
    string? SelectedProviderKey = null,
    string? SelectedProviderModelKey = null,
    MovieGenerationCostRequest? ExpectedPriceIntent = null,
    string? QuoteFingerprint = null,
    string? ProductionShotPrompt = null,
    Guid? ApprovedFrameAssetId = null, bool GenerateAudio = false,
    [property: System.Text.Json.Serialization.JsonIgnore] string? VoiceReferenceData = null);
public sealed record MovieVideoReferenceImage(string Uri, string? Role = null);

public sealed record MovieVideoSubmission(string ProviderJobId);
public sealed record MovieVideoProviderStatus(
    MovieVideoProviderJobStatus Status,
    int ProgressPercent,
    string? ContentType = null,
    string? FileName = null,
    long? SizeBytes = null,
    int? DurationSeconds = null,
    string? MetadataJson = null,
    decimal? ActualCostUsd = null,
    string? Currency = null,
    string? CostBasis = null,
    string? SafeMetadataJson = null,
    decimal? EstimatedCostUsd = null);

public sealed record MovieVideoProviderOutput(
    string ContentType,
    string FileName,
    long SizeBytes,
    Func<CancellationToken, Task<Stream>> OpenReadAsync,
    int? DurationSeconds,
    string? MetadataJson,
    decimal? EstimatedCostUsd,
    decimal? ActualCostUsd,
    string? Currency,
    string? CostBasis,
    string? SafeMetadataJson,
    string? ProviderModelKey = null);

/// <summary>Conservative single-job duration capability advertised by a video adapter.</summary>
public sealed record MovieClipDurationRange(int MinimumSeconds, int MaximumSeconds)
{
    public bool Supports(int seconds) => MinimumSeconds > 0 && MaximumSeconds >= MinimumSeconds
        && seconds >= MinimumSeconds && seconds <= MaximumSeconds;
}

public interface IMovieVideoProvider
{
    string Key { get; }
    // Exact adapter model used for priced SceneClip requests. Unknown providers
    // remain unpriceable by default; callers must not fan out across model rows.
    string? SceneClipPricingModelKey => null;
    // Production can select a distinct model for a draft. Legacy operations
    // and providers without priced variants keep their configured adapter.
    IMovieVideoProvider ForProductionProfile(string? resolution, string? quality) => this;
    bool IsAvailable { get; }
    IReadOnlyCollection<string> SupportedOperations { get; }
    // Unknown adapters fail closed at legacy scene/shot admission. Implementations
    // must declare only durations their own submission contract can accept.
    MovieClipDurationRange? SceneClipDurationRange => null;
    // A description longer than the entire provider prompt limit can never
    // be submitted faithfully. Null means no safe early length assertion.
    // Providers still validate the assembled prompt before outbound submission.
    int? SceneClipPromptMaxCharacters => null;
    // Account for adapter-inserted section labels and newlines before queueing
    // potentially billable work. Unknown adapters default to zero overhead.
    int SceneClipPromptFormattingOverheadCharacters => 0;
    bool SupportsProductionShotPrompt => false;
    bool SupportsApprovedProductionFrame => false;
    // Some adapters include the full world-continuity snapshot in the paid
    // prompt. Opt in only when the adapter actually sends that field so
    // admission and worker checks use the same conservative prompt budget.
    bool SceneClipWorldContextInPrompt => false;
    // A provider may opt in only after mapping these distinct frame/reference
    // fields to its verified submission payload. Unknown adapters fail closed.
    bool SupportsSceneClipFrameReferences => false;
    // Declared only when an adapter can honor the same priced output profile.
    // Unknown providers fail closed before usage reservation or paid submission.
    bool SupportsSceneClipCostIntent(string sourceResolution, string targetResolution,
        string qualityTier, string processingPath, string aspectRatio) => false;
    bool SupportsSceneClipCostIntent(
        string sourceResolution,
        string targetResolution,
        string qualityTier,
        string processingPath,
        int durationSeconds,
        string aspectRatio) => false;
    // SourceImageUri can select a distinct image-to-video execution mode.
    // It is not covered by the base scene-clip quote unless explicitly priced.
    bool SupportsSceneClipSourceImageCostIntent => false;
    // Reference packages are a distinct Movie input mode. Unknown adapters must
    // not queue them as if the base generation quote covered them.
    bool SupportsReferencePackageCostIntent => false;
    Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken);
    Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken);
    Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken);
    Task CancelAsync(string providerJobId, CancellationToken cancellationToken);
    async Task<bool> TryCancelConfirmedAsync(string providerJobId, CancellationToken cancellationToken)
    {
        await CancelAsync(providerJobId, cancellationToken);
        return true;
    }
}

public sealed class MovieProviderUnavailableException(bool wasDispatched = true) : Exception("No movie video provider is configured.")
{
    public bool WasDispatched { get; } = wasDispatched;
}

public sealed class MovieVideoProviderTimeoutException() : Exception("The movie provider did not finish within the configured polling limit.");
public sealed class MovieVideoProviderCancelledException() : OperationCanceledException("The movie provider task was cancelled.");
public sealed class MovieVideoStaleWorkerException() : OperationCanceledException("The movie execution ownership changed.");

public sealed class UnavailableMovieVideoProvider : IMovieVideoProvider
{
    public string Key => "unconfigured";
    public bool IsAvailable => false;
    public IReadOnlyCollection<string> SupportedOperations => [];
    public Task<MovieVideoSubmission> SubmitAsync(MovieVideoGenerationRequest request, CancellationToken cancellationToken) => Task.FromException<MovieVideoSubmission>(new MovieProviderUnavailableException());
    public Task<MovieVideoProviderStatus> GetStatusAsync(string providerJobId, CancellationToken cancellationToken) => Task.FromException<MovieVideoProviderStatus>(new MovieProviderUnavailableException());
    public Task<MovieVideoProviderOutput> RetrieveAsync(string providerJobId, MovieVideoProviderStatus status, CancellationToken cancellationToken) => Task.FromException<MovieVideoProviderOutput>(new MovieProviderUnavailableException());
    public Task CancelAsync(string providerJobId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<bool> TryCancelConfirmedAsync(string providerJobId, CancellationToken cancellationToken) => Task.FromResult(false);
}

public sealed class MovieVideoProviderException(string code, bool transient, string message = "Movie provider request failed.") : Exception(message)
{
    public string Code { get; } = code;
    public bool IsTransient { get; } = transient;
}

public sealed class MovieVideoProviderOutputException : Exception
{
    public MovieVideoProviderOutputException() : this(null) { }

    public MovieVideoProviderOutputException(Taslim.Api.Ai.AiUsageMetadata? usage, Exception? innerException = null)
        : base("The movie provider returned an invalid output.", innerException)
    {
        Usage = usage;
    }

    public Taslim.Api.Ai.AiUsageMetadata? Usage { get; }
}

public sealed record MovieGenerationInput(
    string Operation,
    Guid MovieProjectId,
    Guid MovieClipId,
    Guid? MovieSceneId,
    Guid? MovieShotId,
    string Description,
    int DurationSeconds,
    string AspectRatio,
    string Style,
    string Language,
    string? AdditionalInstructions,
    string? ContinuityGuideJson,
    string? SceneJson,
    string? ShotJson,
    string? SourceImageUri = null,
    string? ContinuationProviderJobId = null,
    string? WorldContextJson = null,
    Guid? SelectiveRegenerationId = null,
    Guid? SourceProductionVersionId = null,
    string? ChangedInputsJson = null,
    string? SelectiveActionType = null,
    string? SelectiveReason = null,
    string? SourceResolution = null,
    string? TargetResolution = null,
    string? ProcessingPath = null,
    string? QualityTier = null,
    string? ContinuitySnapshotHash = null,
    string? ReferencePackageJson = null,
    string? MasterResolution = null,
    bool UpscalingRequested = false,
    int? TakeNumber = null,
    int? TakeCount = null,
    string? FirstFrameImageUri = null,
    string? LastFrameImageUri = null,
    IReadOnlyList<MovieVideoReferenceImage>? ReferenceImages = null,
    // Bind new priced jobs to the adapter selected at admission. Older serialized
    // jobs without this optional field retain their historical execution path.
    string? SelectedProviderKey = null,
    // Production renders persist the exact character context they send to video.
    string? CharacterContinuityJson = null,
    // New priced scene jobs pin the adapter model selected during admission.
    // Older serialized jobs retain their historical execution path.
    string? SelectedProviderModelKey = null,
    // Approved production jobs pin the opaque quote fingerprint displayed at confirmation.
    string? SelectedProviderQuoteFingerprint = null,
    // Scene clips retain the exact priced intent and quote that admitted the job.
    MovieGenerationCostRequest? ExpectedPriceIntent = null,
    string? QuoteFingerprint = null,
    string? ProductionShotPrompt = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    decimal? ConfirmedCustomerMaximumUsd = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? ApprovedFrameAssetId = null, decimal RoutingMarkup = 30m, Guid? RoutingRevision = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool GenerateAudio = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? SpeechRevision = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    MovieAssemblyDialogueCue[]? QuickDialogue = null,
    MovieAssemblyDialogueCue[]? SyncDialogue = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    MovieLayerMix? SoundLayers = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    MovieAssemblyDialogueCue[]? ProductionDialogue = null);

public sealed record MovieProviderReadinessDto(bool Ready, IReadOnlyList<string> SupportedOperations);

public sealed record MovieCinematographyBibleDto(string? Intent, string? PresetId, string? Notes, IReadOnlyList<CinematographyCapabilityReference> CapabilityReferences);
public sealed record MovieGuideDto(Guid Id, string VisualLanguage, string CameraLanguage, string ColorAndLighting, string SoundAndNarration, string ContinuityRules, DateTime UpdatedAt, int CurrentRevisionNumber = 1, int? LockedRevisionNumber = null, DateTime? LockedAt = null, MovieCinematographyBibleDto? CinematographyBible = null);
public sealed record MovieGuideSectionDto(string Type, string ContentJson);
public sealed record MovieGuideRevisionDto(Guid Id, int RevisionNumber, string Status, IReadOnlyList<MovieGuideSectionDto> Sections, Guid CreatedByUserId, DateTime CreatedAt, DateTime? LockedAt, Guid? LockedByUserId);
public sealed record MovieDirectorContextDto(Guid MovieProjectId, Guid MovieGuideId, bool IsAuthoritative, int RevisionNumber, DateTime? LockedAt, IReadOnlyList<MovieGuideSectionDto> Sections);
public sealed record MovieSceneDto(Guid Id, int Sequence, string Title, string Summary, int? DurationSeconds, string? ContinuityNotes, string? Narration, string? Dialogue, IReadOnlyList<MovieShotDto> Shots, IReadOnlyList<MovieClipDto> Clips);
public sealed record MovieShotDto(Guid Id, int Sequence, string Description, string? Purpose, string? Subjects, IReadOnlyList<Guid> SubjectCharacterIds, string? LocationSet, int? DurationSeconds, string? ProductionRequirements, string? ContinuityReferences, string? CameraAndFraming, string? CameraMotion, string? CinematographyJson, string? CinematographySummary, string? Narration, string? Dialogue, string? VisualContinuityNotes, string Status, string PlanState, MovieShotReadinessDto Readiness, string ProductionStage, IReadOnlyList<MovieClipDto> Clips, IReadOnlyList<MovieProductionVersionDto> ProductionVersions, IReadOnlyList<MovieV2TakeDto> Takes, MovieShotProductionContractDto? ProductionContract = null, MovieProductionComplexityAssessmentDto? ProductionComplexity = null, MovieShotQualityRequirementsDto? QualityRequirements = null, MovieAdaptiveResolutionDirectorInputDto? AdaptiveResolutionDirectorInput = null, CinematographyShotPlan? CinematographyPlan = null, Guid? SelectedKeyframeVersionId = null, MovieCameraProfileDto? CameraProfile = null, MovieScreenDirectionPlan? ScreenDirection = null, string? Title = null);
public sealed record MovieCharacterStateDto(Guid Id, string Key, string? Label, string? Wardrobe, string? AgeOrTimeState, string? Appearance, string? InjuryOrCondition, string? LocationOrStoryState, string? ContinuityNotes, DateTime CreatedAt, DateTime UpdatedAt);
public sealed record MovieCharacterRelationshipDto(Guid Id, Guid RelatedCharacterId, string RelatedCharacterName, string RelationshipType, string? Notes);
public sealed record MovieCharacterContinuityLockDto(Guid Id, string FieldKey, string LockedValue, Guid? CharacterStateId, DateTime ApprovedAt);
public sealed record MovieCharacterDto(Guid Id, string Name, string? Role, string Description, string? Appearance, string? PhysicalDescription, string? Wardrobe, string? VoiceReference, string? PersonalityAndStoryNotes, string? VoiceAndPerformance, string? ContinuityNotes, Guid? ReferenceAssetId, IReadOnlyList<Guid> ReferenceAssetIds, IReadOnlyList<MovieCharacterStateDto> States, IReadOnlyList<MovieCharacterRelationshipDto> Relationships, IReadOnlyList<MovieCharacterContinuityLockDto> ContinuityLocks, MovieCharacterProductionSheetDto? ProductionSheet = null, [property: JsonConverter(typeof(MovieVoiceIdConverter))] string? CastVoiceId = null, string? SpeechLanguage = null, string? SpeechDialect = null);
public sealed record MovieCastProjectDto(Guid Id, Guid WorkspaceId, Guid? ProjectId, string Mode, string Status, string Title, string Description, int DurationSeconds, string AspectRatio, string Style, string Language, DateTime CreatedAt, DateTime UpdatedAt);
public sealed record MovieCastCharacterDto(Guid Id, string Name, string? Role, string Description, string? Appearance, Guid? ReferenceAssetId, IReadOnlyList<Guid> ReferenceAssetIds, int ReferenceAssetCount, int StateCount, MovieCharacterStateDto? LatestState, int RelationshipCount, IReadOnlyList<string> RelationshipTypes, int LockedFactCount, IReadOnlyList<string> LockedFieldKeys, DateTime UpdatedAt);
public sealed record MovieCastDto(MovieCastProjectDto Project, IReadOnlyList<MovieCastCharacterDto> Characters);
public sealed record MovieCharacterDetailDto(MovieCastProjectDto Project, MovieCharacterDto Character);
public sealed record MovieLocationDto(Guid Id, string Name, string Description, string? VisualContinuityNotes, Guid? ReferenceAssetId, MovieLocationGeographySheetDto? GeographySheet = null);
public sealed record MovieSetVariationDto(Guid Id, Guid MovieSetId, string Name, string? VisualDescription, string? TimeOfDay, string? Weather, string? Lighting, string? ContinuityNotes, Guid? ReferenceAssetId, bool IsDefault);
public sealed record MovieSetDto(Guid Id, Guid? MovieLocationId, string Name, string Description, string EnvironmentType, string? VisualDescription, string? TimeOfDay, string? Weather, string? ContinuityNotes, Guid? ReferenceAssetId, IReadOnlyList<MovieSetVariationDto> Variations);
public sealed record MoviePropDto(Guid Id, string Name, string Description, string? Category, string? ContinuityNotes, Guid? ReferenceAssetId);
public sealed record MovieWorldReferenceDto(Guid Id, string Name, string Kind, string? Description, string? TagsJson, Guid? AssetId);
public sealed record MovieWorldUsageDto(Guid Id, Guid MovieSceneId, Guid? MovieShotId, string EntityType, Guid EntityId, string? Role);
public sealed record MovieWorldUsageDetailDto(Guid Id, Guid MovieSceneId, Guid? MovieShotId, int SceneSequence, string SceneTitle, int? ShotSequence, string? ShotDescription, string EntityType, Guid EntityId, string EntityName, string? Role, string? ShotTitle = null);
public sealed record MovieContinuityFactDto(Guid Id, string ScopeType, Guid? ScopeId, string FactKey, string FactValue, string? Notes, DateTime UpdatedAt);
public sealed record MovieContinuityLockDto(Guid Id, string EntityType, Guid? EntityId, string FieldName, string LockedValue, string Strength, string? Reason, DateTime CreatedAt, DateTime? ReleasedAt);
public sealed record MovieWorldDto(IReadOnlyList<MovieLocationDto> Locations, IReadOnlyList<MovieSetDto> Sets, IReadOnlyList<MoviePropDto> Props, IReadOnlyList<MovieWorldReferenceDto> References, IReadOnlyList<MovieWorldUsageDto> Usages, IReadOnlyList<MovieContinuityFactDto> Facts, IReadOnlyList<MovieContinuityLockDto> Locks);
public sealed record MovieWorldAssetDto(Guid Id, string Name, string AssetType, string? MimeType, bool HasFile, bool CanPreview);
public sealed record MovieWorldWorkspaceDto(Guid MovieProjectId, Guid WorkspaceId, Guid? ProjectId, string Status, string Title, string Description, int DurationSeconds, string AspectRatio, string Style, string Language, MovieWorldDto World, IReadOnlyList<MovieWorldUsageDetailDto> UsageDetails, IReadOnlyList<MovieWorldAssetDto> Assets);
public sealed record MovieClipDto(Guid Id, Guid? MovieSceneId, Guid? MovieShotId, Guid? GenerationJobId, Guid? AssetId, string Status, int? DurationSeconds, string? MetadataJson, string? ContinuitySnapshotJson, Guid? ContinuitySnapshotId = null, int? ContinuitySnapshotVersion = null, string? ContinuitySnapshotHash = null);
public sealed record MovieAssemblyDto(Guid Id, Guid? GenerationJobId, Guid? AssetId, string Status, string OutputFormat, string? MetadataJson, DateTime CreatedAt, DateTime? CompletedAt);
public sealed record MovieStudioProjectShellDto(Guid Id, Guid WorkspaceId, Guid? ProjectId, string Mode, string Status, string Title, string Description, int DurationSeconds, string AspectRatio, string Style, string Language, string? AdditionalInstructions, DateTime CreatedAt, DateTime UpdatedAt, int? LockedGuideRevisionNumber);
public sealed record MovieStudioProjectDto(Guid Id, Guid WorkspaceId, Guid? ProjectId, string Mode, string Status, string Title, string Description, int DurationSeconds, string AspectRatio, string Style, string Language, string? AdditionalInstructions, DateTime CreatedAt, DateTime UpdatedAt, MovieGuideDto Guide, IReadOnlyList<MovieSceneDto> Scenes, IReadOnlyList<MovieCharacterDto> Characters, IReadOnlyList<MovieLocationDto> Locations, IReadOnlyList<MovieClipDto> Clips, IReadOnlyList<MovieAssemblyDto> Assemblies, MovieWorldDto World, MovieOutputSettings? OutputSettings = null);
public sealed record MovieStudioProjectResponse(MovieStudioProjectDto Project, GenerationJobDto? Job);
public sealed record MovieStudioProviderResponse(MovieProviderReadinessDto Provider);
public sealed record MovieStudioGenerationResponse(MovieStudioProjectDto Project, GenerationJobDto Job, Guid ClipId);
public sealed record MovieSceneGenerationPreviewDto(
    int DurationSeconds,
    string SourceResolution,
    string TargetResolution,
    string QualityTier,
    string ProcessingPath,
    bool ExecutionProfileVerified,
    bool CanConfirmCost,
    GenerationCostPreviewDto? CostGuardrails,
    string? RejectionCode,
    string? RejectionMessage,
    string? ProviderKey = null,
    string? ProviderModelKey = null,
    MovieGenerationCostRequest? PriceIntent = null,
    string? QuoteFingerprint = null);
public sealed record MovieGuideRevisionResponse(MovieGuideRevisionDto Revision, MovieDirectorContextDto? AuthoritativeContext);
public sealed record MovieGuideHistoryResponse(Guid MovieGuideId, int CurrentRevisionNumber, int? LockedRevisionNumber, IReadOnlyList<MovieGuideRevisionDto> Revisions);

public sealed class MovieStudioCreateRequest
{
    public MovieOutputSettings? OutputSettings { get; set; }
    public QuickSpeaker[]? QuickSpeakers { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid? ProjectId { get; set; }
    public string Mode { get; set; } = MovieProjectModes.Full;
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public string AspectRatio { get; set; } = "16:9";
    public string Style { get; set; } = "cinematic";
    public string Language { get; set; } = LanguageCodes.English;
    public string? AdditionalInstructions { get; set; }
    public string? VisualLanguage { get; set; }
    public string? CameraLanguage { get; set; }
    public string? ColorAndLighting { get; set; }
    public string? SoundAndNarration { get; set; }
    public string? ContinuityRules { get; set; }
    public CinematographyIntentSelection? Cinematography { get; set; }
}

public sealed record MovieStudioSceneRequest(string Title, string Summary, int? DurationSeconds, string? ContinuityNotes, string? Narration, string? Dialogue);
public sealed class MovieStudioCharacterRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Role { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? Appearance { get; set; }
    public string? PhysicalDescription { get; set; }
    public string? Wardrobe { get; set; }
    public string? VoiceReference { get; set; }
    [JsonConverter(typeof(MovieVoiceIdConverter))]
    public string? CastVoiceId { get; set; }
    public string? SpeechLanguage { get; set; }
    public string? SpeechDialect { get; set; }
    public string? PersonalityAndStoryNotes { get; set; }
    public string? VoiceAndPerformance { get; set; }
    public string? ContinuityNotes { get; set; }
    public Guid? ReferenceAssetId { get; set; }
    public List<Guid>? ReferenceAssetIds { get; set; }
}
public sealed class MovieStudioCharacterStateRequest
{
    public string Key { get; set; } = string.Empty;
    public string? Label { get; set; }
    public string? Wardrobe { get; set; }
    public string? AgeOrTimeState { get; set; }
    public string? Appearance { get; set; }
    public string? InjuryOrCondition { get; set; }
    public string? LocationOrStoryState { get; set; }
    public string? ContinuityNotes { get; set; }
}
public sealed class MovieStudioCharacterRelationshipRequest
{
    public Guid RelatedCharacterId { get; set; }
    public string RelationshipType { get; set; } = string.Empty;
    public string? Notes { get; set; }
}
public sealed class MovieCharacterContinuityLockRequest
{
    public Guid? CharacterStateId { get; set; }
    public string FieldKey { get; set; } = string.Empty;
    public string LockedValue { get; set; } = string.Empty;
}

public sealed record MovieStudioLocationRequest(string Name, string Description, string? VisualContinuityNotes, Guid? ReferenceAssetId);
public sealed record MovieStudioSetRequest(string Name, string Description, string? EnvironmentType, Guid? MovieLocationId, string? VisualDescription, string? TimeOfDay, string? Weather, string? ContinuityNotes, Guid? ReferenceAssetId);
public sealed record MovieStudioSetVariationRequest(string Name, string? VisualDescription, string? TimeOfDay, string? Weather, string? Lighting, string? ContinuityNotes, Guid? ReferenceAssetId, bool IsDefault = false);
public sealed record MovieProjectPhotoDto(Guid Id, string Name);
public sealed record MovieStudioPropRequest(string Name, string Description, string? Category, string? ContinuityNotes, Guid? ReferenceAssetId, Guid? ProjectPhotoFileId = null);
public sealed record MovieStudioWorldReferenceRequest(string Name, string Kind, string? Description, string? TagsJson, Guid? AssetId);
public sealed record MovieStudioWorldUsageRequest(string EntityType, Guid EntityId, Guid? MovieShotId, string? Role);
public sealed record MovieStudioContinuityFactRequest(string ScopeType, Guid? ScopeId, string FactKey, string FactValue, string? Notes);
public sealed record MovieStudioContinuityLockRequest(string EntityType, Guid? EntityId, string FieldName, string LockedValue, string? Strength, string? Reason);
public sealed class MovieGuideRevisionRequest
{
    public string StoryBibleJson { get; set; } = "{}";
    public string CharacterBibleReferencesJson { get; set; } = "[]";
    public string WorldBibleReferencesJson { get; set; } = "[]";
    public string VisualBibleJson { get; set; } = "{}";
    public string CinematographyBibleJson { get; set; } = "{}";
    public string AudioBibleJson { get; set; } = "{}";
    public string ContinuityBibleJson { get; set; } = "{}";
}
public sealed class MovieGuideLockRequest
{
    public int? RevisionNumber { get; set; }
}
public sealed record MovieStudioShotRequest(string Description, string? CameraAndFraming, string? CameraMotion, int? DurationSeconds, string? Narration, string? Dialogue, string? VisualContinuityNotes, CinematographyIntentSelection? Cinematography = null, string? Purpose = null, string? Subjects = null, string? LocationSet = null, string? ProductionRequirements = null, string? ContinuityReferences = null, IReadOnlyList<Guid>? SubjectCharacterIds = null, string? NarrativeImportance = null, MovieShotComplexityProfile? ProductionComplexity = null, MovieShotQualityRequirements? QualityRequirements = null, string? ContinuitySensitivity = null, string? UpscaleSuitability = null, MovieShotTargetOutputRequirements? TargetOutputRequirements = null, MovieScreenDirectionPlan? ScreenDirection = null, string? Title = null);
public sealed record MovieStudioGuideRequest(string? VisualLanguage, string? CameraLanguage, string? ColorAndLighting, string? SoundAndNarration, string? ContinuityRules, CinematographyIntentSelection? Cinematography = null);
public sealed record MovieStudioGenerationRequest(
    string? Title = null,
    [property: JsonIgnore, BindNever] decimal? EstimatedProviderCostUsd = null,
    [property: JsonIgnore, BindNever] GenerationCostEstimate? InternalCostEstimate = null,
    string? SourceResolution = null,
    string? TargetResolution = null,
    string? QualityTier = null,
    string? ProcessingPath = null,
    int RetryAttempts = 0,
    bool UpscalingRequested = false,
    int UpscalePasses = 0,
    bool AllowReferenceReadinessOverride = false,
    string? ReferenceReadinessOverrideReason = null,
    // Movie generation is a paid operation. The server evaluates the same cost
    // guardrail as the production orchestrator and refuses to queue when the
    // estimate is unavailable or an expensive estimate was not confirmed.
    bool ConfirmationAccepted = false,
    // Nullable for request compatibility; fresh scene/shot queue admission requires
    // all quote fields after canonical idempotent replays have been resolved.
    // Server-side provider selection and price estimation remain authoritative.
    string? ExpectedProviderKey = null,
    string? ExpectedProviderModelKey = null,
    decimal? ExpectedProviderCostUsd = null,
    MovieGenerationCostRequest? ExpectedPriceIntent = null,
    string? ExpectedQuoteFingerprint = null);


public static class MovieStudioValidation
{
    public const int MaxProjectDurationSeconds = MovieDurationBudgetPolicy.MaxMovieDurationSeconds;
    public const int MaxQuickDurationSeconds = MovieDurationBudgetPolicy.MaxShotDurationSeconds;

    public static readonly IReadOnlySet<string> SupportedAspectRatios = new HashSet<string>(StringComparer.Ordinal)
    {
        "16:9", "9:16", "1:1", "4:5", "4:3",
    };

    // Limits mirror the persisted model exactly (TaslimDbContext): MovieProject.Style
    // (100), MovieProject.AdditionalInstructions (8,000), the MovieContinuityGuide
    // creative-direction fields (4,000) and ContinuityRules (8,000). A value that
    // exceeds its column limit must be refused here with the endpoint's 400
    // validation envelope instead of reaching SaveChanges, where the production
    // provider aborts the request with a 500 INTERNAL_ERROR.
    public const int StyleMaxLength = 100;
    public const int AdditionalInstructionsMaxLength = 8_000;
    public const int CreativeDirectionFieldMaxLength = 4_000;
    public const int ContinuityRulesMaxLength = 8_000;
    // A new Full movie also writes the brief to the tighter root Project column.
    // Other create shapes write the description only to MovieProject.Description.
    public const int MovieDescriptionMaxLength = 8_000;
    public const int NewRootProjectDescriptionMaxLength = 2_000;

    public static string? Validate(MovieStudioCreateRequest request, bool fullWorkspace = false)
    {
        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Trim().Length > 160) return "Add a movie title.";
        if (request.OutputSettings is { Valid: false }) return "Choose a valid video quality and resolution.";
        if ((request.Mode != MovieProjectModes.Quick || request.OutputSettings?.Voiceover != true) && request.QuickSpeakers is { Length: > 0 })
            return "Select character voices to include the supplied lines.";
        var descriptionMaxLength = !fullWorkspace && request.Mode == MovieProjectModes.Full && request.ProjectId is null
            ? NewRootProjectDescriptionMaxLength
            : MovieDescriptionMaxLength;
        if ((!fullWorkspace || request.Mode != MovieProjectModes.Full) && string.IsNullOrWhiteSpace(request.Description)
            || request.Description is null || request.Description.Trim().Length > descriptionMaxLength)
            return $"Describe the movie in 1–{descriptionMaxLength:N0} characters.";
        if (request.Mode is not (MovieProjectModes.Quick or MovieProjectModes.Full)) return "Choose Quick Movie or Full Movie Project.";
        var maxDurationSeconds = request.Mode == MovieProjectModes.Full ? MaxProjectDurationSeconds : MaxQuickDurationSeconds;
        if (request.DurationSeconds < 1 || request.DurationSeconds > maxDurationSeconds)
            return request.Mode == MovieProjectModes.Full
                ? $"Movie duration must be between 1 second and {MaxProjectDurationSeconds / 60} minutes."
                : $"Quick Movie duration must be between 1 second and {MaxQuickDurationSeconds / 60} minutes.";
        if (!SupportedAspectRatios.Contains(request.AspectRatio)) return "Choose a supported aspect ratio.";
        if (!LanguageCodes.Supported.Contains(request.Language)) return "Choose English, Arabic, or Kurdish.";
        if (request.Style is not null && request.Style.Trim().Length > StyleMaxLength) return $"Visual style must be {StyleMaxLength} characters or fewer.";
        if (Exceeds(request.AdditionalInstructions, AdditionalInstructionsMaxLength)) return $"Additional instructions must be {AdditionalInstructionsMaxLength:N0} characters or fewer.";
        if (Exceeds(request.VisualLanguage, CreativeDirectionFieldMaxLength)
            || Exceeds(request.CameraLanguage, CreativeDirectionFieldMaxLength)
            || Exceeds(request.ColorAndLighting, CreativeDirectionFieldMaxLength)
            || Exceeds(request.SoundAndNarration, CreativeDirectionFieldMaxLength))
            return $"Creative direction fields must be {CreativeDirectionFieldMaxLength:N0} characters or fewer.";
        if (Exceeds(request.ContinuityRules, ContinuityRulesMaxLength)) return $"Continuity rules must be {ContinuityRulesMaxLength:N0} characters or fewer.";
        var cinematographyValidation = CinematographyIntentValidator.Validate(request.Cinematography);
        if (cinematographyValidation is not null) return cinematographyValidation;
        return null;
    }

    private static bool Exceeds(string? value, int max) => value is not null && value.Trim().Length > max;
}

public static class MovieStudioOperations
{
    public const string QuickMovie = "quick_movie";
    public const string SceneClip = "scene_clip";
    public const string Assembly = "assembly";
}

public static class MovieStudioHelpers
{
    public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    public static string CleanRequired(string value) => value.Trim();
}
