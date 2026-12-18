using Microsoft.AspNetCore.Identity;

namespace Taslim.Api.Domain;

public static class LanguageCodes
{
    public const string English = "en";
    public const string Arabic = "ar";
    public const string Kurdish = "ku";

    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        English, Arabic, Kurdish,
    };
}

public static class OutputPreferences
{
    public const string Concise = "concise";
    public const string Balanced = "balanced";
    public const string Detailed = "detailed";
    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Concise, Balanced, Detailed,
    };
}

public static class OnboardingIntents
{
    public const string Project = "project";
    public const string Chat = "chat";
    public const string Image = "image";
    public const string Document = "document";
    public const string Presentation = "presentation";
    public const string Research = "research";

    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Project, Chat, Image, Document, Presentation, Research,
    };
}

public enum WorkspaceType
{
    Personal,
    Business,
}

public enum WorkspaceRole
{
    Owner,
    Admin,
    Member,
}

public static class ProjectTypes
{
    public const string General = "General";
    public const string Movie = "Movie";
    public const string Marketing = "Marketing";
    public const string Business = "Business";
    public const string Research = "Research";
    public const string Education = "Education";
    public const string Development = "Development";

    public static readonly IReadOnlySet<string> Initial = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        General, Movie, Marketing, Business, Research, Education, Development,
    };
}

public static class ProjectStatuses
{
    public const string Active = "Active";
    public const string Archived = "Archived";
}

public static class GenerationJobTypes
{
    public const string SystemTest = "system.test";
    public const string ImageGenerate = "image.generate";
    public const string DocumentGenerate = "document.generate";
    public const string PresentationGenerate = "presentation.generate";
    public const string ResearchGenerate = "research.generate";
    public const string SocialGenerate = "social.generate";
    public const string MovieQuickGenerate = "movie.quick.generate";
    public const string MovieClipGenerate = "movie.clip.generate";
    public const string MovieAssembly = "movie.assembly";

    public static readonly IReadOnlySet<string> MovieTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        MovieQuickGenerate, MovieClipGenerate, MovieAssembly,
    };
    public const string MusicGenerate = "music.generate";
    public const string VoiceGenerate = "voice.generate";
    public const string MovieDialogueVoiceGenerate = "movie.dialogue.voice.generate";
    public const string MovieVoiceEnroll = "voice.private.enroll";
    public const string MovieSoundGenerate = "movie.sound.generate";

    public static readonly IReadOnlySet<string> MovieDialogueVoiceTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        MovieDialogueVoiceGenerate,
    };
    public static readonly IReadOnlySet<string> MovieSoundTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        MovieSoundGenerate,
    };

    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        SystemTest,
        ImageGenerate,
        DocumentGenerate,
        PresentationGenerate,
        ResearchGenerate,
        SocialGenerate,
        MovieQuickGenerate,
        MovieClipGenerate,
        MovieAssembly,
        MusicGenerate,
        VoiceGenerate,
        MovieDialogueVoiceGenerate,
        MovieVoiceEnroll,
        MovieSoundGenerate,
    };
}

public enum GenerationJobStatus
{
    Pending,
    Queued,
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

public static class GenerationJobOutputTypes
{
    public const string StoredFile = "stored_file";
    public const string Json = "json";
}

public static class GenerationJobErrorCodes
{
    public const string TypeNotSupported = "JOB_TYPE_NOT_SUPPORTED";
    public const string ProviderSpendReceiptRequired = "PROVIDER_SPEND_RECEIPT_REQUIRED";
    public const string Cancelled = "JOB_CANCELLED";
    public const string Poisoned = "JOB_POISONED";
    public const string RetryExhausted = Poisoned;
    public const string ProviderOutcomeUnconfirmed = "GENERATION_PROVIDER_OUTCOME_UNCONFIRMED";
    public const string ProviderOutcomeRetryBlocked = "GENERATION_PROVIDER_OUTCOME_RETRY_BLOCKED";
    public const string ExecutionFailed = "JOB_EXECUTION_FAILED";
    public const string NoBillableAsset = "GENERATION_NO_BILLABLE_ASSET";
    public const string NotCancellable = "JOB_NOT_CANCELLABLE";
    public const string NotFound = "JOB_NOT_FOUND";
    public const string DedicatedRouteRequired = "JOB_TYPE_ROUTE_NOT_ALLOWED";
    public const string ImageRequestInvalid = "IMAGE_REQUEST_INVALID";
    public const string ImageProviderUnavailable = "IMAGE_PROVIDER_UNAVAILABLE";
    public const string ImageStudioUnavailable = "IMAGE_STUDIO_UNAVAILABLE";
    public const string ImageGenerationFailed = "IMAGE_GENERATION_FAILED";
    public const string ImageOutputInvalid = "IMAGE_OUTPUT_INVALID";
    public const string ImageOutputStorageFailed = "IMAGE_OUTPUT_STORAGE_FAILED";
    public const string ImageCancelled = "IMAGE_CANCELLED";
    public const string ImageSafetyRefusal = "IMAGE_SAFETY_REFUSAL";
    public const string ImageReferenceNotSupported = "IMAGE_REFERENCE_NOT_SUPPORTED";
    public const string DocumentRequestInvalid = "DOCUMENT_REQUEST_INVALID";
    public const string DocumentStudioUnavailable = "DOCUMENT_STUDIO_UNAVAILABLE";
    public const string DocumentAttachmentUnavailable = "DOCUMENT_ATTACHMENT_UNAVAILABLE";
    public const string DocumentAttachmentExtractionFailed = "DOCUMENT_ATTACHMENT_EXTRACTION_FAILED";
    public const string DocumentContextTooLarge = "DOCUMENT_CONTEXT_TOO_LARGE";
    public const string DocumentProviderUnavailable = "DOCUMENT_PROVIDER_UNAVAILABLE";
    public const string DocumentProviderConfiguration = "DOCUMENT_PROVIDER_CONFIGURATION";
    public const string DocumentProviderUnsupportedRequest = "DOCUMENT_PROVIDER_UNSUPPORTED_REQUEST";
    public const string DocumentProviderRateLimited = "DOCUMENT_PROVIDER_RATE_LIMITED";
    public const string DocumentProviderTransientFailure = "DOCUMENT_PROVIDER_TRANSIENT_FAILURE";
    public const string DocumentGenerationFailed = "DOCUMENT_GENERATION_FAILED";
    public const string DocumentOutputInvalid = "DOCUMENT_OUTPUT_INVALID";
    public const string DocumentRenderFailed = "DOCUMENT_RENDER_FAILED";
    public const string DocumentStorageFailed = "DOCUMENT_STORAGE_FAILED";
    public const string DocumentCancelled = "DOCUMENT_CANCELLED";
    public const string PresentationRequestInvalid = "PRESENTATION_REQUEST_INVALID";
    public const string PresentationAttachmentUnavailable = "PRESENTATION_ATTACHMENT_UNAVAILABLE";
    public const string PresentationAttachmentExtractionFailed = "PRESENTATION_ATTACHMENT_EXTRACTION_FAILED";
    public const string PresentationContextTooLarge = "PRESENTATION_CONTEXT_TOO_LARGE";
    public const string PresentationProviderUnavailable = "PRESENTATION_PROVIDER_UNAVAILABLE";
    public const string PresentationProviderConfiguration = "PRESENTATION_PROVIDER_CONFIGURATION";
    public const string PresentationProviderUnsupportedRequest = "PRESENTATION_PROVIDER_UNSUPPORTED_REQUEST";
    public const string PresentationProviderRateLimited = "PRESENTATION_PROVIDER_RATE_LIMITED";
    public const string PresentationProviderTransientFailure = "PRESENTATION_PROVIDER_TRANSIENT_FAILURE";
    public const string PresentationGenerationFailed = "PRESENTATION_GENERATION_FAILED";
    public const string PresentationOutputInvalid = "PRESENTATION_OUTPUT_INVALID";
    public const string PresentationRenderFailed = "PRESENTATION_RENDER_FAILED";
    public const string PresentationStorageFailed = "PRESENTATION_STORAGE_FAILED";
    public const string PresentationCancelled = "PRESENTATION_CANCELLED";
    public const string ResearchRequestInvalid = "RESEARCH_REQUEST_INVALID";
    public const string ResearchStudioUnavailable = "RESEARCH_STUDIO_UNAVAILABLE";
    public const string ResearchPricingUnavailable = "RESEARCH_PRICING_UNAVAILABLE";
    public const string ResearchSourceUnavailable = "RESEARCH_SOURCE_UNAVAILABLE";
    public const string ResearchWebSourcesUnavailable = "RESEARCH_WEB_SOURCES_UNAVAILABLE";
    public const string ResearchUserSourcesUnavailable = "RESEARCH_USER_SOURCES_UNAVAILABLE";
    public const string ResearchSourceFetchFailed = "RESEARCH_SOURCE_FETCH_FAILED";
    public const string ResearchSourceExtractionFailed = "RESEARCH_SOURCE_EXTRACTION_FAILED";
    public const string ResearchSearchUnavailable = "RESEARCH_SEARCH_UNAVAILABLE";
    public const string ResearchSearchFailed = "RESEARCH_SEARCH_FAILED";
    public const string ResearchContextTooLarge = "RESEARCH_CONTEXT_TOO_LARGE";
    public const string ResearchProviderUnavailable = "RESEARCH_PROVIDER_UNAVAILABLE";
    public const string ResearchGenerationFailed = "RESEARCH_GENERATION_FAILED";
    public const string ResearchOutputInvalid = "RESEARCH_OUTPUT_INVALID";
    public const string ResearchCitationValidationFailed = "RESEARCH_CITATION_VALIDATION_FAILED";
    public const string ResearchRenderFailed = "RESEARCH_RENDER_FAILED";
    public const string ResearchStorageFailed = "RESEARCH_STORAGE_FAILED";
    public const string ResearchCancelled = "RESEARCH_CANCELLED";
    public const string SocialRequestInvalid = "SOCIAL_REQUEST_INVALID";
    public const string SocialStudioUnavailable = "SOCIAL_STUDIO_UNAVAILABLE";
    public const string SocialContextUnavailable = "SOCIAL_CONTEXT_UNAVAILABLE";
    public const string SocialContextTooLarge = "SOCIAL_CONTEXT_TOO_LARGE";
    public const string SocialProviderUnavailable = "SOCIAL_PROVIDER_UNAVAILABLE";
    public const string SocialProviderConfiguration = "SOCIAL_PROVIDER_CONFIGURATION";
    public const string SocialProviderUnsupportedRequest = "SOCIAL_PROVIDER_UNSUPPORTED_REQUEST";
    public const string SocialProviderRateLimited = "SOCIAL_PROVIDER_RATE_LIMITED";
    public const string SocialProviderTransientFailure = "SOCIAL_PROVIDER_TRANSIENT_FAILURE";
    public const string SocialGenerationFailed = "SOCIAL_GENERATION_FAILED";
    public const string SocialOutputInvalid = "SOCIAL_OUTPUT_INVALID";
    public const string SocialStorageFailed = "SOCIAL_STORAGE_FAILED";
    public const string SocialCancelled = "SOCIAL_CANCELLED";
    public const string MovieProviderUnavailable = "MOVIE_PROVIDER_UNAVAILABLE";
    public const string MovieAssemblyProviderUnavailable = "MOVIE_ASSEMBLY_EXECUTOR_UNAVAILABLE";
    public const string MovieAssemblyQueueFailed = "MOVIE_ASSEMBLY_QUEUE_FAILED";
    public const string MovieAssemblyTargetInvalid = "MOVIE_ASSEMBLY_TARGET_INVALID";
    public const string MovieAssemblyInputInvalid = "MOVIE_ASSEMBLY_INPUT_INVALID";
    public const string MovieAssemblySourceUnavailable = "MOVIE_ASSEMBLY_SOURCE_UNAVAILABLE";
    public const string MovieAssemblyExecutionFailed = "MOVIE_ASSEMBLY_EXECUTION_FAILED";
    public const string MovieAssemblyOutputInvalid = "MOVIE_ASSEMBLY_OUTPUT_INVALID";
    public const string MovieAssemblyQcFailed = "MOVIE_ASSEMBLY_QC_FAILED";
    public const string MovieAssemblyCancelled = "MOVIE_ASSEMBLY_CANCELLED";
    public const string MovieProviderTimeout = "MOVIE_PROVIDER_TIMEOUT";
    public const string MovieProviderUnsupportedRequest = "MOVIE_PROVIDER_UNSUPPORTED_REQUEST";
    public const string MovieCancelled = "MOVIE_CANCELLED";
    public const string MovieGenerationFailed = "MOVIE_GENERATION_FAILED";
    public const string MovieOutputInvalid = "MOVIE_OUTPUT_INVALID";
    public const string MovieOutputStorageFailed = "MOVIE_OUTPUT_STORAGE_FAILED";
    public const string MusicRequestInvalid = "MUSIC_REQUEST_INVALID";
    public const string MusicStudioUnavailable = "MUSIC_STUDIO_UNAVAILABLE";
    public const string MusicGenreUnsupported = "MUSIC_GENRE_UNSUPPORTED";
    public const string MusicMoodUnsupported = "MUSIC_MOOD_UNSUPPORTED";
    public const string MusicDurationUnsupported = "MUSIC_DURATION_UNSUPPORTED";
    public const string MusicVocalPreferenceUnsupported = "MUSIC_VOCAL_PREFERENCE_UNSUPPORTED";
    public const string MusicLanguageUnsupported = "MUSIC_LANGUAGE_UNSUPPORTED";
    public const string MusicPricingUnavailable = "MUSIC_PRICING_UNAVAILABLE";
    public const string MusicProviderUnavailable = "MUSIC_PROVIDER_UNAVAILABLE";
    public const string MusicProviderCostEstimateUnavailable = "MUSIC_PROVIDER_COST_ESTIMATE_UNAVAILABLE";
    public const string MusicProviderTimeout = "MUSIC_PROVIDER_TIMEOUT";
    public const string MusicProviderRateLimited = "MUSIC_PROVIDER_RATE_LIMITED";
    public const string MusicPromptRejected = "MUSIC_PROMPT_REJECTED";
    public const string MusicProviderInvalidRequest = "MUSIC_PROVIDER_INVALID_REQUEST";
    public const string MusicGenerationFailed = "MUSIC_GENERATION_FAILED";
    public const string MusicOutputInvalid = "MUSIC_OUTPUT_INVALID";
    public const string MusicOutputStorageFailed = "MUSIC_OUTPUT_STORAGE_FAILED";
    public const string MusicOutputRetrievalFailed = "MUSIC_OUTPUT_RETRIEVAL_FAILED";
    public const string MusicRetrievalRetryBlocked = "MUSIC_RETRIEVAL_RETRY_BLOCKED";
    public const string MusicProviderSubmissionUnconfirmed = "MUSIC_PROVIDER_SUBMISSION_UNCONFIRMED";
    public const string MusicSubmissionRetryBlocked = "MUSIC_SUBMISSION_RETRY_BLOCKED";
    public const string MusicCancelled = "MUSIC_CANCELLED";
    // F-36: the member cancelled a music job whose paid submission the provider had ALREADY accepted,
    // and no provider-side cancellation is established, so the accepted attempt may still finish and
    // still bill. Distinct from MUSIC_CANCELLED above (nothing was submitted, a retry is safe), and
    // both codes are refused by RetryAsync: the first blocks a second paid submission, the second
    // records that a finished track exists but was never delivered.
    public const string MusicCancelledUnconfirmedSubmission = "MUSIC_CANCELLED_UNCONFIRMED_SUBMISSION";
    public const string MusicCancelledUndeliveredOutput = "MUSIC_CANCELLED_UNDELIVERED_OUTPUT";
    public const string MovieSoundRequestInvalid = "MOVIE_SOUND_REQUEST_INVALID";
    public const string MovieSoundCueInvalid = "MOVIE_SOUND_CUE_INVALID";
    public const string MovieSoundKindInvalid = "MOVIE_SOUND_KIND_INVALID";
    public const string MovieSoundLayerInvalid = "MOVIE_SOUND_LAYER_INVALID";
    public const string MovieSoundAssetInvalid = "MOVIE_SOUND_ASSET_INVALID";
    public const string MovieSoundNotReady = "MOVIE_SOUND_NOT_READY";
    public const string MovieSoundProviderUnavailable = "MOVIE_SOUND_PROVIDER_UNAVAILABLE";
    public const string MovieSoundOutputInvalid = "MOVIE_SOUND_OUTPUT_INVALID";
    public const string MovieSoundOutputStorageFailed = "MOVIE_SOUND_OUTPUT_STORAGE_FAILED";
    public const string MovieSoundGenerationFailed = "MOVIE_SOUND_GENERATION_FAILED";
    public const string MovieSoundCancelled = "MOVIE_SOUND_CANCELLED";
    public const string VoiceRequestInvalid = "VOICE_REQUEST_INVALID";
    public const string VoiceStudioUnavailable = "VOICE_STUDIO_UNAVAILABLE";
    public const string VoiceProviderUnavailable = "VOICE_PROVIDER_UNAVAILABLE";
    public const string VoiceProviderAuthentication = "VOICE_PROVIDER_AUTHENTICATION_FAILED";
    public const string VoiceProviderRateLimited = "VOICE_PROVIDER_RATE_LIMITED";
    public const string VoiceProviderTimeout = "VOICE_PROVIDER_TIMEOUT";
    public const string VoiceProviderInvalidInput = "VOICE_PROVIDER_INVALID_INPUT";
    public const string VoiceProviderFailed = "VOICE_PROVIDER_FAILED";
    public const string VoiceProviderUnsupportedRequest = "VOICE_PROVIDER_UNSUPPORTED_REQUEST";
    public const string VoiceLanguageUnsupported = "VOICE_LANGUAGE_UNSUPPORTED";
    public const string VoiceOutputInvalid = "VOICE_OUTPUT_INVALID";
    public const string VoiceOutputStorageFailed = "VOICE_OUTPUT_STORAGE_FAILED";
    public const string VoiceCancelled = "VOICE_CANCELLED";
    public const string MovieDialogueVoiceRequestInvalid = "MOVIE_DIALOGUE_VOICE_REQUEST_INVALID";
    public const string MovieDialogueVoiceProviderUnavailable = "MOVIE_DIALOGUE_VOICE_PROVIDER_UNAVAILABLE";
    public const string MovieDialogueVoiceOutputInvalid = "MOVIE_DIALOGUE_VOICE_OUTPUT_INVALID";
    public const string MovieDialogueVoiceGenerationFailed = "MOVIE_DIALOGUE_VOICE_GENERATION_FAILED";
    public const string MovieDialogueVoiceCancelled = "MOVIE_DIALOGUE_VOICE_CANCELLED";
}

public static class AssetTypes
{
    public const string Image = "image";
    public const string Document = "document";
    public const string Presentation = "presentation";
    public const string Video = "video";
    public const string Audio = "audio";
    public const string Music = "music";
    public const string Research = "research";
    public const string Social = "social";
    public const string File = "file";
    public const string Other = "other";

    public static readonly IReadOnlySet<string> Supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Image, Document, Presentation, Video, Audio, Music, Research, Social, File, Other,
    };
}

public static class AssetRepresentationTypes
{
    public const string Docx = "docx";
    public const string Pdf = "pdf";
    public const string Pptx = "pptx";
}

public enum AssetStatus
{
    Active,
    Archived,
}

public static class PersonalMemoryCategories
{
    public const string Preference = "Preference";
    public const string Personal = "Personal";
    public const string Business = "Business";
    public const string Writing = "Writing";
    public const string Language = "Language";
    public const string Other = "Other";

    public static readonly IReadOnlySet<string> Initial = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Preference, Personal, Business, Writing, Language, Other,
    };
}

public static class PersonalMemorySources
{
    public const string Manual = "Manual";
}

public enum StoredFileStatus
{
    Uploading,
    Ready,
    Processing,
    Failed,
    Deleted,
}

public enum FileExtractionStatus
{
    NotStarted,
    Processing,
    Ready,
    Failed,
    NotApplicable,
}

public static class FileStorageProviders
{
    public const string Local = "Local";
    public const string S3Compatible = "S3Compatible";
}

public static class FileContentTypes
{
    public static readonly IReadOnlyDictionary<string, string> AllowedExtensions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".txt"] = "text/plain",
        [".md"] = "text/markdown",
        [".csv"] = "text/csv",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".webp"] = "image/webp",
    };

    public static bool IsImage(string extension) => extension is ".jpg" or ".jpeg" or ".png" or ".webp";
    public static bool IsTextExtractable(string extension) => extension is ".pdf" or ".docx" or ".txt" or ".md" or ".csv" or ".xlsx";
}

public sealed class ApplicationUser : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = string.Empty;
    public string PreferredLanguage { get; set; } = LanguageCodes.English;
    public string DefaultGenerationLanguage { get; set; } = LanguageCodes.English;
    public string TimeZone { get; set; } = "UTC";
    public string OutputPreference { get; set; } = OutputPreferences.Balanced;
    public bool IncludeSourceLinks { get; set; } = true;
    public DateTime? OnboardingCompletedAt { get; set; }
    public string? OnboardingIntent { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }
    public bool IsActive { get; set; } = true;

    public ICollection<WorkspaceMember> WorkspaceMemberships { get; set; } = [];
}

// Absence means off. Opting out removes this account's consent.
public sealed class MovieEconomyRenderOptIn
{
    public Guid UserId { get; set; }
    public DateTime OptedInAt { get; set; }
}

public sealed class Workspace
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public WorkspaceType Type { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public bool IsArchived { get; set; }

    public ICollection<WorkspaceMember> Members { get; set; } = [];
    public ICollection<Project> Projects { get; set; } = [];
    public ICollection<Conversation> Conversations { get; set; } = [];
    public ICollection<StoredFile> Files { get; set; } = [];
    public ICollection<Asset> Assets { get; set; } = [];
}

public sealed class WorkspaceMember
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid UserId { get; set; }
    public WorkspaceRole Role { get; set; }
    public DateTime JoinedAt { get; set; }

    public Workspace Workspace { get; set; } = null!;
    public ApplicationUser User { get; set; } = null!;
}

public sealed class Project
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Instructions { get; set; }
    public string? ContextNotes { get; set; }
    public string Type { get; set; } = ProjectTypes.General;
    public string Status { get; set; } = ProjectStatuses.Active;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? ArchivedAt { get; set; }

    public Workspace Workspace { get; set; } = null!;
    public ICollection<StoredFile> Files { get; set; } = [];
    public ICollection<Asset> Assets { get; set; } = [];
}

public sealed class PersonalMemory
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid WorkspaceId { get; set; }
    public string Category { get; set; } = PersonalMemoryCategories.Other;
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string Source { get; set; } = PersonalMemorySources.Manual;
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public ApplicationUser User { get; set; } = null!;
    public Workspace Workspace { get; set; } = null!;
}

public enum ConversationStatus
{
    Active,
    Archived,
}

public enum ChatMessageRole
{
    User,
    Assistant,
    System,
    Tool,
}

public enum ChatMessageStatus
{
    Pending,
    Completed,
    Failed,
}

public enum UsageFeature
{
    Chat,
    Generation,
    Image,
    Movie,
    Voice,
    Music,
    Document,
    Research,
    Presentation,
    Social,
}

public enum UsageTransactionStatus
{
    Pending,
    Completed,
    Failed,
    Cancelled,
    Refunded,
}
public enum UsageTransactionAdjustmentType
{
    Refund,
    Reversal,
}
public static class UsageCostBasis
{
    public const string Actual = "Actual";
    public const string Estimated = "Estimated";
    public const string Manual = "Manual";
    public const string Unknown = "Unknown";
}

public enum UsageChargeUnit
{
    Usd,
}

public sealed class Conversation
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid UserId { get; set; }
    public string Title { get; set; } = string.Empty;
    public ConversationStatus Status { get; set; } = ConversationStatus.Active;
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? LastMessageAt { get; set; }
    public long NextMessageSequence { get; set; }

    public Workspace Workspace { get; set; } = null!;
    public Project? Project { get; set; }
    public ApplicationUser User { get; set; } = null!;
    public ICollection<ChatMessage> Messages { get; set; } = [];
    public ICollection<StoredFile> Files { get; set; } = [];
}

public sealed class ChatMessage
{
    public Guid Id { get; set; }
    public Guid ConversationId { get; set; }
    public ChatMessageRole Role { get; set; }
    public string Content { get; set; } = string.Empty;
    public ChatMessageStatus Status { get; set; } = ChatMessageStatus.Pending;
    public DateTime CreatedAt { get; set; }
    public long Sequence { get; set; }
    public string? RequestId { get; set; }
    public Guid? RegenerationTargetMessageId { get; set; }

    // Reserved for future attachment manifests stored outside PostgreSQL.
    public string? AttachmentManifestJson { get; set; }
    public string? ProviderKey { get; set; }
    public string? ModelKey { get; set; }
    public int? InputTokens { get; set; }
    public int? CachedInputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public decimal? EstimatedCost { get; set; }
    public decimal? ActualCost { get; set; }
    public int? LatencyMs { get; set; }
    public string? FinishReason { get; set; }

    public Conversation Conversation { get; set; } = null!;
    public ICollection<ChatMessageAttachment> Attachments { get; set; } = [];
}

public sealed class StoredFile
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid UserId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? ConversationId { get; set; }
    public string OriginalFileName { get; set; } = string.Empty;
    public string StoredFileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public string Extension { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string StorageProvider { get; set; } = FileStorageProviders.Local;
    public string StorageKey { get; set; } = string.Empty;
    public StoredFileStatus Status { get; set; } = StoredFileStatus.Uploading;
    public DateTime CreatedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public FileExtractionStatus TextExtractionStatus { get; set; } = FileExtractionStatus.NotStarted;
    public string? ExtractedText { get; set; }
    public int? ExtractedTextLength { get; set; }
    public string? MetadataJson { get; set; }
    public string? ContentHashSha256 { get; set; }
    public string? ContainerFormat { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public double? DurationSeconds { get; set; }
    public DateTime? RetainUntil { get; set; }
    public DateTime? DeletedAt { get; set; }

    public Workspace Workspace { get; set; } = null!;
    public ApplicationUser User { get; set; } = null!;
    public Project? Project { get; set; }
    public Conversation? Conversation { get; set; }
    public ICollection<ChatMessageAttachment> Attachments { get; set; } = [];
    public ICollection<GenerationJobOutput> GenerationJobOutputs { get; set; } = [];
    public ICollection<Asset> Assets { get; set; } = [];
    public ICollection<AssetRepresentation> AssetRepresentations { get; set; } = [];
    public ICollection<GeneratedMediaProvenance> GeneratedMediaProvenance { get; set; } = [];
}

public sealed class GenerationJob
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? ProviderRoutingRevision { get; set; }
    public Guid Id { get; set; }
    public Guid? RetryOfJobId { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid CreatedByUserId { get; set; }
    public string JobType { get; set; } = string.Empty;
    public GenerationJobStatus Status { get; set; } = GenerationJobStatus.Pending;
    public string? Title { get; set; }
    public string? Provider { get; set; }
    public string? ProviderModel { get; set; }
    public decimal? EstimatedProviderCostUsd { get; set; }
    public bool? EstimatedProviderCostKnown { get; set; }
    public string? CostEstimateJson { get; set; }
    public string InputJson { get; set; } = "{}";
    public string? IdempotencyKey { get; set; }
    public string? RequestFingerprint { get; set; }
    public string? RequestId { get; set; }
    public string? ResultJson { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public int ProgressPercent { get; set; }
    public bool CancellationRequested { get; set; }
    public int RetryCount { get; set; }
    public Guid ConcurrencyToken { get; set; } = Guid.NewGuid();
    public DateTime CreatedAt { get; set; }
    public DateTime? QueuedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? FailedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
    public DateTime? ClaimExpiresAt { get; set; }

    public Workspace Workspace { get; set; } = null!;
    public GenerationJob? RetryOfJob { get; set; }
    public ICollection<GenerationJob> Retries { get; set; } = [];
    public Project? Project { get; set; }
    public ApplicationUser CreatedByUser { get; set; } = null!;
    public ICollection<GenerationJobOutput> Outputs { get; set; } = [];
    public ICollection<Asset> Assets { get; set; } = [];
    public ICollection<GeneratedMediaProvenance> GeneratedMediaProvenance { get; set; } = [];
    public ICollection<ResearchSource> ResearchSources { get; set; } = [];
    public ICollection<GenerationProviderAttempt> ProviderAttempts { get; set; } = [];
}

public enum GenerationProviderAttemptStatus
{
    Started,
    Succeeded,
    Failed,
    Cancelled,
    SpendPending,
    NotDispatched,
    Rejected,
}

public sealed class GenerationProviderAttempt
{
    public Guid Id { get; set; }
    public Guid GenerationJobId { get; set; }
    public Guid JobConcurrencyToken { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string? Capability { get; set; }
    public int AttemptNumber { get; set; }
    public int RetryNumber { get; set; }
    public bool IsRetry { get; set; }
    public bool IsFallback { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string? Model { get; set; }
    public string? ProviderExecutionId { get; set; }
    public string? ProviderAccountKey { get; set; }
    public GenerationProviderAttemptStatus Status { get; set; } = GenerationProviderAttemptStatus.Started;
    public string ResultClassification { get; set; } = "Started";
    public bool RateLimited { get; set; }
    public bool TimedOut { get; set; }
    public bool CircuitOpen { get; set; }
    public bool QualityControlRejected { get; set; }
    public decimal? EstimatedProviderCostUsd { get; set; }
    public bool EstimatedProviderCostKnown { get; set; }
    public decimal? ActualProviderCostUsd { get; set; }
    public bool ActualProviderCostKnown { get; set; }
    public bool ProviderSpendReceiptVerified { get; set; }
    public string? ProviderSpendReceiptId { get; set; }
    public string? ProviderSpendReceiptDigest { get; set; }
    public string? ProviderSpendReceiptKind { get; set; }
    public string? ProviderSpendReceiptCurrency { get; set; }
    public string? ProviderSpendReceiptSource { get; set; }
    public DateTime? ProviderSpendReceiptVerifiedAt { get; set; }
    public DateTime ProviderSpendReceiptLastCheckedAt { get; set; } = DateTime.UnixEpoch;
    public string? CostEstimateJson { get; set; }
    public string? FailureCode { get; set; }
    public string? PricingVersion { get; set; }
    public string? PricingSnapshotJson { get; set; }
    public string Currency { get; set; } = UsageCurrencies.Usd;
    public string? SafeMetadataJson { get; set; }
    public long? LatencyMs { get; set; }
    public string FinalizationKey { get; set; } = string.Empty;
    public DateTime StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    public GenerationJob GenerationJob { get; set; } = null!;
}

public sealed class ResearchSource
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid GenerationJobId { get; set; }
    public Guid? StoredFileId { get; set; }
    public string CitationId { get; set; } = string.Empty;
    public string? Url { get; set; }
    public string? CanonicalUrl { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Domain { get; set; } = string.Empty;
    public string? Publisher { get; set; }
    public DateTime? PublishedAt { get; set; }
    public DateTime RetrievedAt { get; set; }
    public string SourceType { get; set; } = "web";
    public string? Snippet { get; set; }
    public string? ExtractedText { get; set; }
    public string? SearchQuery { get; set; }
    public int Rank { get; set; }
    public bool IsSelected { get; set; }
    public string? MetadataJson { get; set; }

    public Workspace Workspace { get; set; } = null!;
    public GenerationJob GenerationJob { get; set; } = null!;
    public StoredFile? StoredFile { get; set; }
    public ICollection<ResearchEvidence> Evidence { get; set; } = [];
}

public sealed class ResearchEvidence
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid GenerationJobId { get; set; }
    public Guid ResearchSourceId { get; set; }
    public string Topic { get; set; } = string.Empty;
    public string Excerpt { get; set; } = string.Empty;
    public string? Context { get; set; }
    public DateTime? PublishedAt { get; set; }
    public DateTime CreatedAt { get; set; }

    public Workspace Workspace { get; set; } = null!;
    public GenerationJob GenerationJob { get; set; } = null!;
    public ResearchSource ResearchSource { get; set; } = null!;
}

public sealed class Asset
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid CreatedByUserId { get; set; }
    public Guid? StoredFileId { get; set; }
    public Guid? SourceGenerationJobId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string AssetType { get; set; } = AssetTypes.File;
    public string? MimeType { get; set; }
    public AssetStatus Status { get; set; } = AssetStatus.Active;
    public string? MetadataJson { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? ArchivedAt { get; set; }

    public Workspace Workspace { get; set; } = null!;
    public Project? Project { get; set; }
    public ApplicationUser CreatedByUser { get; set; } = null!;
    public StoredFile? StoredFile { get; set; }
    public GenerationJob? SourceGenerationJob { get; set; }
    public ICollection<AssetRepresentation> Representations { get; set; } = [];
    public ICollection<GeneratedMediaProvenance> GeneratedMediaProvenance { get; set; } = [];
}

public sealed class AssetRepresentation
{
    public Guid Id { get; set; }
    public Guid AssetId { get; set; }
    public Guid StoredFileId { get; set; }
    public string RepresentationType { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public DateTime CreatedAt { get; set; }

    public Asset Asset { get; set; } = null!;
    public StoredFile StoredFile { get; set; } = null!;
}

public sealed class GeneratedMediaProvenance
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid StoredFileId { get; set; }
    public Guid GenerationJobId { get; set; }
    public Guid? AssetId { get; set; }
    public Guid? MovieTakeId { get; set; }
    public Guid? MovieClipId { get; set; }
    public string OutputType { get; set; } = string.Empty;
    public string IngestionKey { get; set; } = string.Empty;
    public string ContentHashSha256 { get; set; } = string.Empty;
    public string? ParentContentHashSha256 { get; set; }
    public string ChainHashSha256 { get; set; } = string.Empty;
    public string? SafeMetadataJson { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? RetainUntil { get; set; }
    public DateTime? CleanedAt { get; set; }
    public string? CleanupReason { get; set; }

    public Workspace Workspace { get; set; } = null!;
    public StoredFile StoredFile { get; set; } = null!;
    public GenerationJob GenerationJob { get; set; } = null!;
    public Asset? Asset { get; set; }
}

public sealed class GenerationJobOutput
{
    public Guid Id { get; set; }
    public Guid GenerationJobId { get; set; }
    public Guid? StoredFileId { get; set; }
    public string OutputType { get; set; } = string.Empty;
    public string? MetadataJson { get; set; }
    public DateTime CreatedAt { get; set; }

    public GenerationJob GenerationJob { get; set; } = null!;
    public StoredFile? StoredFile { get; set; }
}

public sealed class ActivityReadState
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid GenerationJobId { get; set; }
    public DateTime ReadAt { get; set; }

    public ApplicationUser User { get; set; } = null!;
    public GenerationJob GenerationJob { get; set; } = null!;
}

public sealed class ChatMessageAttachment
{
    public Guid ChatMessageId { get; set; }
    public Guid StoredFileId { get; set; }
    public int SortOrder { get; set; }

    public ChatMessage ChatMessage { get; set; } = null!;
    public StoredFile StoredFile { get; set; } = null!;
}

public sealed class UsageTransaction
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid UserId { get; set; }
    public Guid? ProjectId { get; set; }
    public Guid? ConversationId { get; set; }
    public Guid? GenerationJobId { get; set; }
    public string RequestId { get; set; } = string.Empty;
    public UsageFeature Feature { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public UsageTransactionStatus Status { get; set; } = UsageTransactionStatus.Pending;
    public int? InputTokens { get; set; }
    public int? CachedInputTokens { get; set; }
    public int? OutputTokens { get; set; }
    public int? ImageInputTokens { get; set; }
    public int? ImageOutputTokens { get; set; }
    public int? LatencyMs { get; set; }
    public decimal? EstimatedProviderCostUsd { get; set; }
    public decimal ProviderCostUsd { get; set; }
    public bool ProviderCostKnown { get; set; }
    public decimal ChargedAmount { get; set; }
    public decimal ReversedAmount { get; set; }
    public bool IsBillable { get; set; }
    public UsageChargeUnit ChargedUnit { get; set; } = UsageChargeUnit.Usd;
    public string Currency { get; set; } = "USD";
    public string? CostBasis { get; set; }
    public string? PricingVersion { get; set; }
    public string? PricingSnapshotJson { get; set; }
    public string? CostEstimateJson { get; set; }
    public string? SafeMetadataJson { get; set; }
    public bool IsAnomalous { get; set; }
    public string? AnomalyCode { get; set; }
    public DateTime? AnomalyDetectedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ReservedAt { get; set; }
    public DateTime? ActualRecordedAt { get; set; }
    public DateTime? BillableAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? RefundedAt { get; set; }
    public string? FailureCode { get; set; }

    public GenerationJob? GenerationJob { get; set; }
    public ICollection<UsageTransactionAdjustment> Adjustments { get; set; } = [];
    public decimal NetChargedAmount => Math.Max(0m, ChargedAmount - ReversedAmount);
}

public sealed class UsageTransactionAdjustment
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid UsageTransactionId { get; set; }
    public UsageTransactionAdjustmentType Type { get; set; }
    public decimal AmountUsd { get; set; }
    public string Currency { get; set; } = UsageCurrencies.Usd;
    public string IdempotencyKey { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public Guid? ActorUserId { get; set; }
    public DateTime CreatedAt { get; set; }

    public Workspace Workspace { get; set; } = null!;
    public UsageTransaction UsageTransaction { get; set; } = null!;
}

public sealed record AiProviderDefinition(string Key, string Name, bool Enabled);

public sealed record AiModelDefinition(
    string ProviderKey,
    string ModelKey,
    string Name,
    string Capabilities,
    int ContextWindow,
    bool SupportsStreaming,
    bool SupportsVision,
    bool SupportsTools,
    string CostTier);
