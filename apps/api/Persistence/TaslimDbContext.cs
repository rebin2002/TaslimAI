using Taslim.Api.Registration;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Taslim.Api.AcademicEvidence.Persistence;
using Taslim.Api.AcademicIntegration.Persistence;
using Taslim.Api.Autopilot;
using Taslim.Api.Benchmarking;
using Taslim.Api.Domain;
using Taslim.Api.Finance;
using Taslim.Api.Movies;
using Taslim.Api.Notifications;
using Taslim.Api.Operations;
using Taslim.Api.Upscaling;

namespace Taslim.Api.Persistence;

public sealed class TaslimDbContext(DbContextOptions<TaslimDbContext> options)
    : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>(options), IDataProtectionKeyContext
{
    public DbSet<Workspace> Workspaces => Set<Workspace>();
    public DbSet<WorkspaceMember> WorkspaceMembers => Set<WorkspaceMember>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<UsageTransaction> UsageTransactions => Set<UsageTransaction>();
    public DbSet<UsageTransactionAdjustment> UsageTransactionAdjustments => Set<UsageTransactionAdjustment>();
    public DbSet<PersonalMemory> PersonalMemories => Set<PersonalMemory>();
    public DbSet<StoredFile> StoredFiles => Set<StoredFile>();
    public DbSet<ChatMessageAttachment> ChatMessageAttachments => Set<ChatMessageAttachment>();
    public DbSet<GenerationJob> GenerationJobs => Set<GenerationJob>();
    public DbSet<GenerationJobOutput> GenerationJobOutputs => Set<GenerationJobOutput>();
    public DbSet<GeneratedMediaProvenance> GeneratedMediaProvenance => Set<GeneratedMediaProvenance>();
    public DbSet<GenerationProviderAttempt> GenerationProviderAttempts => Set<GenerationProviderAttempt>();
    public DbSet<UpscalingJob> UpscalingJobs => Set<UpscalingJob>();
    public DbSet<UpscalingAttempt> UpscalingAttempts => Set<UpscalingAttempt>();
    public DbSet<UpscalingQualityHandoff> UpscalingQualityHandoffs => Set<UpscalingQualityHandoff>();
    public DbSet<ProviderCapabilityPricing> ProviderCapabilityPricings => Set<ProviderCapabilityPricing>();
    public DbSet<ProviderCircuit> ProviderCircuits => Set<ProviderCircuit>();
    public DbSet<ProviderExecutionFinalization> ProviderExecutionFinalizations => Set<ProviderExecutionFinalization>();
    public DbSet<ActivityReadState> ActivityReadStates => Set<ActivityReadState>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<Asset> Assets => Set<Asset>();
    public DbSet<AssetRepresentation> AssetRepresentations => Set<AssetRepresentation>();
    public DbSet<ResearchSource> ResearchSources => Set<ResearchSource>();
    public DbSet<ResearchEvidence> ResearchEvidence => Set<ResearchEvidence>();
    public DbSet<ProviderBenchmarkRun> ProviderBenchmarkRuns => Set<ProviderBenchmarkRun>();
    public DbSet<ProviderBenchmarkScenario> ProviderBenchmarkScenarios => Set<ProviderBenchmarkScenario>();
    public DbSet<ProviderBenchmarkMeasurement> ProviderBenchmarkMeasurements => Set<ProviderBenchmarkMeasurement>();
    public DbSet<ProviderBenchmarkEvidence> ProviderBenchmarkEvidence => Set<ProviderBenchmarkEvidence>();
    public DbSet<GenerationWorkerHeartbeat> GenerationWorkerHeartbeats => Set<GenerationWorkerHeartbeat>();
    public DbSet<AdminOperationAuditEvent> AdminOperationAuditEvents => Set<AdminOperationAuditEvent>();
    public DbSet<ProviderRoutePolicy> ProviderRoutePolicies => Set<ProviderRoutePolicy>();
    public DbSet<ProviderRouteAttempt> ProviderRouteAttempts => Set<ProviderRouteAttempt>();
    public DbSet<MusicOwnerMarginSetting> MusicOwnerMarginSettings => Set<MusicOwnerMarginSetting>();
    public DbSet<AutopilotEvent> AutopilotEvents => Set<AutopilotEvent>();
    public DbSet<AutopilotRun> AutopilotRuns => Set<AutopilotRun>();
    public DbSet<AutopilotWaveTask> AutopilotWaveTasks => Set<AutopilotWaveTask>();
    public DbSet<AutopilotGateEvaluation> AutopilotGateEvaluations => Set<AutopilotGateEvaluation>();
    public DbSet<AutopilotReleaseHandoff> AutopilotReleaseHandoffs => Set<AutopilotReleaseHandoff>();
    public DbSet<AutopilotLock> AutopilotLocks => Set<AutopilotLock>();
    public DbSet<AutopilotAuditEvent> AutopilotAuditEvents => Set<AutopilotAuditEvent>();
    public DbSet<AutopilotControlState> AutopilotControlStates => Set<AutopilotControlState>();
    public DbSet<AutopilotWaveLaunchBatch> AutopilotWaveLaunchBatches => Set<AutopilotWaveLaunchBatch>();
    public DbSet<AutopilotWaveLaunchTask> AutopilotWaveLaunchTasks => Set<AutopilotWaveLaunchTask>();
    public DbSet<AutopilotBacklogItem> AutopilotBacklogItems => Set<AutopilotBacklogItem>();
        public DbSet<Plan> Plans => Set<Plan>();
        public DbSet<Subscription> Subscriptions => Set<Subscription>();
        public DbSet<BillingPeriod> BillingPeriods => Set<BillingPeriod>();
        public DbSet<CreditEntitlement> CreditEntitlements => Set<CreditEntitlement>();
        public DbSet<CreditLedgerEntry> CreditLedgerEntries => Set<CreditLedgerEntry>();
        public DbSet<CreditLedgerAllocation> CreditLedgerAllocations => Set<CreditLedgerAllocation>();
        public DbSet<ProviderCustomerReference> ProviderCustomerReferences => Set<ProviderCustomerReference>();
        public DbSet<CheckoutSession> CheckoutSessions => Set<CheckoutSession>();
        public DbSet<PaymentAttempt> PaymentAttempts => Set<PaymentAttempt>();
        public DbSet<PaymentEvent> PaymentEvents => Set<PaymentEvent>();
        public DbSet<FinancePayment> FinancePayments => Set<FinancePayment>();
        public DbSet<FinanceRefund> FinanceRefunds => Set<FinanceRefund>();
        public DbSet<WaylSettlement> WaylSettlements => Set<WaylSettlement>();
        public DbSet<WaylSettlementLine> WaylSettlementLines => Set<WaylSettlementLine>();
        public DbSet<ProviderBill> ProviderBills => Set<ProviderBill>();
        public DbSet<ProviderWalletStatement> ProviderWalletStatements => Set<ProviderWalletStatement>();
        public DbSet<PaymentRefund> PaymentRefunds => Set<PaymentRefund>();
        public DbSet<SubscriptionLifecycleEvent> SubscriptionLifecycleEvents => Set<SubscriptionLifecycleEvent>();
        public DbSet<PaymentReconciliationRecord> PaymentReconciliationRecords => Set<PaymentReconciliationRecord>();
        public DbSet<MovieProject> MovieProjects => Set<MovieProject>();
    public DbSet<MovieProductionKit> MovieProductionKits => Set<MovieProductionKit>();
    public DbSet<MovieProductionKitRevision> MovieProductionKitRevisions => Set<MovieProductionKitRevision>();
    public DbSet<MovieProductionKitReference> MovieProductionKitReferences => Set<MovieProductionKitReference>();
    public DbSet<MovieMissingInsertDecision> MovieMissingInsertDecisions => Set<MovieMissingInsertDecision>();
    public DbSet<MovieAct> MovieActs => Set<MovieAct>();
    public DbSet<MovieSequence> MovieSequences => Set<MovieSequence>();
    public DbSet<MovieStory> MovieStories => Set<MovieStory>();
    public DbSet<MovieStoryRevision> MovieStoryRevisions => Set<MovieStoryRevision>();
    public DbSet<MovieScreenplayScene> MovieScreenplayScenes => Set<MovieScreenplayScene>();
    public DbSet<MovieScreenplayElement> MovieScreenplayElements => Set<MovieScreenplayElement>();
    public DbSet<MovieContinuityGuide> MovieContinuityGuides => Set<MovieContinuityGuide>();
    public DbSet<MovieGuideRevision> MovieGuideRevisions => Set<MovieGuideRevision>();
    public DbSet<MovieScene> MovieScenes => Set<MovieScene>();
    public DbSet<MovieCharacter> MovieCharacters => Set<MovieCharacter>();
    public DbSet<MovieCharacterState> MovieCharacterStates => Set<MovieCharacterState>();
    public DbSet<MovieCharacterReferenceAsset> MovieCharacterReferenceAssets => Set<MovieCharacterReferenceAsset>();
    public DbSet<MovieCharacterRelationship> MovieCharacterRelationships => Set<MovieCharacterRelationship>();
    public DbSet<MovieCharacterContinuityLock> MovieCharacterContinuityLocks => Set<MovieCharacterContinuityLock>();
    public DbSet<MovieCharacterContinuitySnapshot> MovieCharacterContinuitySnapshots => Set<MovieCharacterContinuitySnapshot>();
    public DbSet<MovieCharacterProductionSheet> MovieCharacterProductionSheets => Set<MovieCharacterProductionSheet>();
    public DbSet<MovieCharacterProductionSheetVersion> MovieCharacterProductionSheetVersions => Set<MovieCharacterProductionSheetVersion>();
    public DbSet<MovieCharacterProductionSheetLook> MovieCharacterProductionSheetLooks => Set<MovieCharacterProductionSheetLook>();
    public DbSet<MovieLocation> MovieLocations => Set<MovieLocation>();
    public DbSet<MovieLocationGeographySheet> MovieLocationGeographySheets => Set<MovieLocationGeographySheet>();
    public DbSet<MovieLocationGeographyVariant> MovieLocationGeographyVariants => Set<MovieLocationGeographyVariant>();
    public DbSet<MovieSet> MovieSets => Set<MovieSet>();
    public DbSet<MovieSetVariation> MovieSetVariations => Set<MovieSetVariation>();
    public DbSet<MovieProp> MovieProps => Set<MovieProp>();
    public DbSet<MoviePropBible> MoviePropBibles => Set<MoviePropBible>();
    public DbSet<MoviePropBibleReference> MoviePropBibleReferences => Set<MoviePropBibleReference>();
    public DbSet<MoviePropBibleVariant> MoviePropBibleVariants => Set<MoviePropBibleVariant>();
    public DbSet<MoviePropBibleVersion> MoviePropBibleVersions => Set<MoviePropBibleVersion>();
    public DbSet<MovieWorldReference> MovieWorldReferences => Set<MovieWorldReference>();
    public DbSet<MovieWorldReferenceLink> MovieWorldReferenceLinks => Set<MovieWorldReferenceLink>();
    public DbSet<MovieWorldUsage> MovieWorldUsages => Set<MovieWorldUsage>();
    public DbSet<MovieContinuityFact> MovieContinuityFacts => Set<MovieContinuityFact>();
    public DbSet<MovieContinuityLock> MovieContinuityLocks => Set<MovieContinuityLock>();
    public DbSet<MovieShot> MovieShots => Set<MovieShot>();
    public DbSet<MovieClip> MovieClips => Set<MovieClip>();
    public DbSet<MovieAssembly> MovieAssemblies => Set<MovieAssembly>();
    public DbSet<MovieTimeline> MovieTimelines => Set<MovieTimeline>();
    public DbSet<MovieTimelineRevision> MovieTimelineRevisions => Set<MovieTimelineRevision>();
    public DbSet<MovieTimelineTrack> MovieTimelineTracks => Set<MovieTimelineTrack>();
    public DbSet<MovieTimelineItem> MovieTimelineItems => Set<MovieTimelineItem>();
    public DbSet<MovieTimelineTransitionEdit> MovieTimelineTransitionEdits => Set<MovieTimelineTransitionEdit>();
    public DbSet<MovieCaptionTrack> MovieCaptionTracks => Set<MovieCaptionTrack>();
    public DbSet<MovieCaptionCue> MovieCaptionCues => Set<MovieCaptionCue>();
    public DbSet<MovieTake> MovieTakes => Set<MovieTake>();
    public DbSet<MovieTakeApproval> MovieTakeApprovals => Set<MovieTakeApproval>();
    public DbSet<MovieTakeSelect> MovieTakeSelects => Set<MovieTakeSelect>();
    public DbSet<MovieDialogueLine> MovieDialogueLines => Set<MovieDialogueLine>();
    public DbSet<MovieDialogueTake> MovieDialogueTakes => Set<MovieDialogueTake>();
    public DbSet<MovieDialogueTakeApproval> MovieDialogueTakeApprovals => Set<MovieDialogueTakeApproval>();
    public DbSet<MovieTakeUpscaleAudit> MovieTakeUpscaleAudits => Set<MovieTakeUpscaleAudit>();
    public DbSet<MovieRegenerationRequest> MovieRegenerationRequests => Set<MovieRegenerationRequest>();
    public DbSet<MovieVideoProviderExecution> MovieVideoProviderExecutions => Set<MovieVideoProviderExecution>();
    public DbSet<MovieFinalMaster> MovieFinalMasters => Set<MovieFinalMaster>();
    public DbSet<MovieProductionVersion> MovieProductionVersions => Set<MovieProductionVersion>();
    public DbSet<MovieProductionVersionAsset> MovieProductionVersionAssets => Set<MovieProductionVersionAsset>();
    public DbSet<MovieProductionStageTransition> MovieProductionStageTransitions => Set<MovieProductionStageTransition>();
    public DbSet<MovieProductionComplexityAssessment> MovieProductionComplexityAssessments => Set<MovieProductionComplexityAssessment>();
    public DbSet<MovieProductionCheckpoint> MovieProductionCheckpoints => Set<MovieProductionCheckpoint>();
    public DbSet<MovieReferenceReadinessOverrideAudit> MovieReferenceReadinessOverrideAudits => Set<MovieReferenceReadinessOverrideAudit>();
    public DbSet<MovieTeamMember> MovieTeamMembers => Set<MovieTeamMember>();
    public DbSet<MovieTeamMemberPermission> MovieTeamMemberPermissions => Set<MovieTeamMemberPermission>();
    public DbSet<MovieComment> MovieComments => Set<MovieComment>();
    public DbSet<MovieCommentMention> MovieCommentMentions => Set<MovieCommentMention>();
    public DbSet<MovieReview> MovieReviews => Set<MovieReview>();
    public DbSet<MovieProductionAssignment> MovieProductionAssignments => Set<MovieProductionAssignment>();
    public DbSet<MovieProductionCredit> MovieProductionCredits => Set<MovieProductionCredit>();
    public DbSet<MovieSoundLibraryReference> MovieSoundLibraryReferences => Set<MovieSoundLibraryReference>();
    public DbSet<MovieSoundTrack> MovieSoundTracks => Set<MovieSoundTrack>();
    public DbSet<MovieSoundApproval> MovieSoundApprovals => Set<MovieSoundApproval>();
    public DbSet<MovieSoundtrackCue> MovieSoundtrackCues => Set<MovieSoundtrackCue>();
    public DbSet<MovieSoundtrackCueVersion> MovieSoundtrackCueVersions => Set<MovieSoundtrackCueVersion>();
    public DbSet<MovieSoundtrackCueVersionReview> MovieSoundtrackCueVersionReviews => Set<MovieSoundtrackCueVersionReview>();
    public DbSet<MovieSoundtrackAudioAssetProvenance> MovieSoundtrackAudioAssetProvenance => Set<MovieSoundtrackAudioAssetProvenance>();
    public DbSet<MovieSoundtrackDuckingIntent> MovieSoundtrackDuckingIntents => Set<MovieSoundtrackDuckingIntent>();
    public DbSet<DirectorProjectContext> DirectorProjectContexts => Set<DirectorProjectContext>();
    public DbSet<DirectorProposal> DirectorProposals => Set<DirectorProposal>();
    public DbSet<DirectorAction> DirectorActions => Set<DirectorAction>();
    public DbSet<DirectorActionResult> DirectorActionResults => Set<DirectorActionResult>();
    public DbSet<DirectorDecision> DirectorDecisions => Set<DirectorDecision>();
    public DbSet<DirectorHistoryEvent> DirectorHistoryEvents => Set<DirectorHistoryEvent>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<PasswordResetEmailOutboxEntry> PasswordResetEmailOutbox => Set<PasswordResetEmailOutboxEntry>();

    public DbSet<SignupOtpLimit> SignupOtpLimits => Set<SignupOtpLimit>();
    public DbSet<SignupChallenge> SignupChallenges => Set<SignupChallenge>();
    public DbSet<SignupPhoneClaim> SignupPhoneClaims => Set<SignupPhoneClaim>();
    public DbSet<MovieEconomyRenderOptIn> MovieEconomyRenderOptIns => Set<MovieEconomyRenderOptIn>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.ApplyConfiguration(new FinancePaymentConfiguration());
        builder.ApplyConfiguration(new FinanceRefundConfiguration());
        builder.ApplyConfiguration(new WaylSettlementConfiguration());
        builder.ApplyConfiguration(new WaylSettlementLineConfiguration());
        builder.ApplyConfiguration(new ProviderBillConfiguration());
        builder.ApplyConfiguration(new ProviderWalletStatementConfiguration());

        builder.Entity<SignupOtpLimit>(entity =>
        {
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.Revision).IsConcurrencyToken();
            entity.ToTable(t => t.HasCheckConstraint("CK_SignupOtpLimits_Singleton", "\"Id\" = 1 AND \"DailyLimit\" > 0"));
        });
        builder.Entity<SignupChallenge>(entity =>
        {
            entity.Property(x => x.PhoneHash).HasMaxLength(64);
            entity.Property(x => x.EmailHash).HasMaxLength(64);
            entity.HasIndex(x => x.CreatedAt);
            entity.HasIndex(x => new { x.PhoneHash, x.CreatedAt });
            entity.HasIndex(x => new { x.EmailHash, x.CreatedAt });
        });
        builder.Entity<SignupPhoneClaim>(entity =>
        {
            entity.HasKey(x => x.PhoneHash);
            entity.Property(x => x.PhoneHash).HasMaxLength(64);
            entity.Property(x => x.KeyId).HasMaxLength(64);
            entity.HasIndex(x => x.UserId).IsUnique();
        });

        builder.Entity<ApplicationUser>(entity =>
        {
            entity.Property(user => user.DisplayName).HasMaxLength(120).IsRequired();
            entity.Property(user => user.PreferredLanguage).HasMaxLength(5).IsRequired();
            entity.Property(user => user.DefaultGenerationLanguage).HasMaxLength(5).IsRequired();
            entity.Property(user => user.TimeZone).HasMaxLength(100).IsRequired();
            entity.Property(user => user.OutputPreference).HasMaxLength(32).IsRequired();
            entity.Property(user => user.IncludeSourceLinks).HasDefaultValue(true).IsRequired();
            entity.Property(user => user.OnboardingIntent).HasMaxLength(50);
            entity.Property(user => user.CreatedAt).IsRequired();
            entity.Property(user => user.UpdatedAt).IsRequired();
        });

        builder.Entity<MovieEconomyRenderOptIn>(entity =>
        {
            entity.HasKey(item => item.UserId);
            entity.Property(item => item.UserId).ValueGeneratedNever();
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(item => item.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<PasswordResetEmailOutboxEntry>(entity =>
        {
            entity.ToTable("PasswordResetEmailOutbox");
            entity.HasKey(item => item.UserId);
            entity.Property(item => item.LastRequestedAt).IsConcurrencyToken().IsRequired();
            entity.Property(item => item.NextAttemptAt).IsRequired();
            entity.Property(item => item.LeaseExpiresAt).IsConcurrencyToken();
            entity.Property(item => item.Status).HasMaxLength(20).IsConcurrencyToken().IsRequired();
            entity.Property(item => item.AttemptCount).IsRequired();
            entity.Property(item => item.LastFailureCode).HasMaxLength(80);
            entity.HasIndex(item => new { item.Status, item.NextAttemptAt });
            entity.HasIndex(item => item.LeaseExpiresAt);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(item => item.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Workspace>(entity =>
        {
            entity.HasKey(workspace => workspace.Id);
            entity.Property(workspace => workspace.Name).HasMaxLength(140).IsRequired();
            entity.Property(workspace => workspace.Slug).HasMaxLength(160).IsRequired();
            entity.Property(workspace => workspace.Type).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.HasIndex(workspace => workspace.Slug).IsUnique();
        });

        builder.Entity<WorkspaceMember>(entity =>
        {
            entity.HasKey(member => member.Id);
            entity.Property(member => member.Role).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.HasIndex(member => new { member.WorkspaceId, member.UserId }).IsUnique();
            entity.HasIndex(member => member.UserId);
            entity.HasOne(member => member.Workspace)
                .WithMany(workspace => workspace.Members)
                .HasForeignKey(member => member.WorkspaceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(member => member.User)
                .WithMany(user => user.WorkspaceMemberships)
                .HasForeignKey(member => member.UserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Project>(entity =>
        {
            entity.HasKey(project => project.Id);
            entity.Property(project => project.Name).HasMaxLength(160).IsRequired();
            entity.Property(project => project.Description).HasMaxLength(2000);
            entity.Property(project => project.Instructions).HasMaxLength(4000);
            entity.Property(project => project.ContextNotes).HasMaxLength(8000);
            entity.Property(project => project.Type).HasMaxLength(50).IsRequired();
            entity.Property(project => project.Status).HasMaxLength(30).IsRequired();
            entity.HasIndex(project => project.WorkspaceId);
            entity.HasIndex(project => new { project.WorkspaceId, project.Status });
            entity.HasOne(project => project.Workspace)
                .WithMany(workspace => workspace.Projects)
                .HasForeignKey(project => project.WorkspaceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<PersonalMemory>(entity =>
        {
            entity.HasKey(memory => memory.Id);
            entity.Property(memory => memory.Category).HasMaxLength(30).IsRequired();
            entity.Property(memory => memory.Title).HasMaxLength(160).IsRequired();
            entity.Property(memory => memory.Content).HasMaxLength(4000).IsRequired();
            entity.Property(memory => memory.Source).HasMaxLength(30).IsRequired();
            entity.Property(memory => memory.IsActive).IsRequired();
            entity.Property(memory => memory.CreatedAt).IsRequired();
            entity.Property(memory => memory.UpdatedAt).IsRequired();
            entity.HasIndex(memory => new { memory.WorkspaceId, memory.UserId });
            entity.HasIndex(memory => new { memory.UserId, memory.IsActive });
            entity.HasIndex(memory => new { memory.WorkspaceId, memory.UpdatedAt });
            entity.HasOne(memory => memory.User)
                .WithMany()
                .HasForeignKey(memory => memory.UserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(memory => memory.Workspace)
                .WithMany()
                .HasForeignKey(memory => memory.WorkspaceId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<MovieProject>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Mode).HasMaxLength(20).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Title).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.AspectRatio).HasMaxLength(20).IsRequired();
            entity.Property(item => item.Style).HasMaxLength(100).IsRequired();
            entity.Property(item => item.Language).HasMaxLength(5).IsRequired();
            entity.Property(item => item.AdditionalInstructions).HasMaxLength(8_000);
            entity.Property(item => item.ProductionStatus).HasMaxLength(40).HasDefaultValue(MovieProductionStatuses.Draft).IsRequired();
            entity.Property(item => item.QualityLevel).HasMaxLength(20).HasDefaultValue(MovieQualityLevels.Standard).IsRequired();
            entity.Property(item => item.AutoDirectorEnabled).IsRequired();
            entity.HasIndex(item => new { item.WorkspaceId, item.UpdatedAt });
            entity.HasIndex(item => item.ProjectId);
            entity.HasOne(item => item.Workspace).WithMany().HasForeignKey(item => item.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.Project).WithMany().HasForeignKey(item => item.ProjectId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<GenerationWorkerHeartbeat>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.WorkerId).HasMaxLength(160).IsRequired();
            entity.Property(item => item.InstanceId).HasMaxLength(80).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(20).IsRequired();
            entity.HasIndex(item => item.WorkerId).IsUnique();
            entity.HasIndex(item => item.LastSeenAt);
        });
        builder.Entity<AdminOperationAuditEvent>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Action).HasMaxLength(80).IsRequired();
            entity.Property(item => item.TargetType).HasMaxLength(80).IsRequired();
            entity.Property(item => item.Outcome).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(500);
            entity.Property(item => item.RequestId).HasMaxLength(128);
            entity.Property(item => item.BeforeState).HasMaxLength(500);
            entity.Property(item => item.AfterState).HasMaxLength(500);
            entity.HasIndex(item => new { item.CreatedAt, item.Action });
            entity.HasIndex(item => new { item.TargetType, item.TargetId, item.CreatedAt });
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(item => item.ActorUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MusicOwnerMarginSetting>(entity =>
        {
            entity.ToTable("MusicOwnerMarginSettings", table =>
            {
                table.HasCheckConstraint("CK_MusicOwnerMarginSettings_Singleton", "\"Id\" = 1");
                table.HasCheckConstraint("CK_MusicOwnerMarginSettings_MinimumMarginPercent", "\"MinimumMarginPercent\" >= 0 AND \"MinimumMarginPercent\" <= 100");
            });
            entity.HasKey(item => item.Id);
            entity.Property(item => item.MinimumMarginPercent)
                .HasColumnType("numeric")
                .HasDefaultValue(MusicOwnerMarginDefaults.MinimumMarginPercent)
                .IsRequired();
            entity.HasData(new MusicOwnerMarginSetting
            {
                Id = MusicOwnerMarginDefaults.SingletonId,
                MinimumMarginPercent = MusicOwnerMarginDefaults.MinimumMarginPercent,
            });
        });
        builder.Entity<MovieProductionKit>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.CurrentRevisionNumber).IsRequired();
            entity.Property(item => item.LockedRevisionNumber);
            entity.Property(item => item.CreatedAt).IsRequired();
            entity.Property(item => item.UpdatedAt).IsRequired();
            entity.HasIndex(item => item.MovieProjectId).IsUnique();
            entity.HasIndex(item => new { item.MovieProjectId, item.UpdatedAt });
            entity.HasOne(item => item.MovieProject).WithOne().HasForeignKey<MovieProductionKit>(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.LockedByUser).WithMany().HasForeignKey(item => item.LockedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieProductionKitRevision>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.SourceGuideHash).HasMaxLength(64).IsRequired();
            entity.Property(item => item.Notes).HasMaxLength(4_000);
            entity.Property(item => item.ReviewNote).HasMaxLength(4_000);
            entity.Property(item => item.RevisionHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(item => new { item.MovieProductionKitId, item.RevisionNumber }).IsUnique();
            entity.HasIndex(item => new { item.MovieProductionKitId, item.Status });
            entity.HasOne(item => item.Kit).WithMany(item => item.Revisions).HasForeignKey(item => item.MovieProductionKitId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.SourceGuideRevision).WithMany().HasForeignKey(item => item.SourceGuideRevisionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ReviewedByUser).WithMany().HasForeignKey(item => item.ReviewedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.LockedByUser).WithMany().HasForeignKey(item => item.LockedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieProductionKitReference>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ReferenceType).HasMaxLength(40).IsRequired();
            entity.Property(item => item.Label).HasMaxLength(300);
            entity.Property(item => item.Role).HasMaxLength(160);
            entity.Property(item => item.SourceHash).HasMaxLength(64).IsRequired();
            entity.Property(item => item.ProvenanceJson).HasMaxLength(4_000).IsRequired();
            entity.HasIndex(item => new { item.MovieProductionKitRevisionId, item.SortOrder });
            entity.HasIndex(item => new { item.ReferenceType, item.SourceId });
            entity.HasIndex(item => new { item.MovieProductionKitRevisionId, item.ReferenceType, item.SourceId, item.SourceRevision }).IsUnique();
            entity.HasOne(item => item.Revision).WithMany(item => item.References).HasForeignKey(item => item.MovieProductionKitRevisionId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieMissingInsertDecision>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ContractVersion).HasMaxLength(80).IsRequired();
            entity.Property(item => item.InsertType).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(2_000).IsRequired();
            entity.Property(item => item.Purpose).HasMaxLength(2_000).IsRequired();
            entity.Property(item => item.ProposalGroundingJson).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.ContinuityAnchorJson).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.ScreenDirectionAnchorJson).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.ProductionKitHash).HasMaxLength(64);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.ReviewNote).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieProjectId, item.TimelineRevisionId, item.ProposalId }).IsUnique();
            entity.HasIndex(item => new { item.MovieProjectId, item.Status, item.CreatedAt });
            entity.HasIndex(item => item.TimelineRevisionId);
            entity.HasIndex(item => item.AnchorTakeId);
            entity.HasIndex(item => item.AnchorSelectId);
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ReviewedByUser).WithMany().HasForeignKey(item => item.ReviewedByUserId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.AppliedByUser).WithMany().HasForeignKey(item => item.AppliedByUserId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieAct>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Title).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Summary).HasMaxLength(8_000);
            entity.Property(item => item.Status).HasMaxLength(30).HasDefaultValue(MovieHierarchyStatuses.Planned).IsRequired();
            entity.HasIndex(item => new { item.MovieProjectId, item.Sequence }).IsUnique();
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Acts).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieSequence>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Title).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Summary).HasMaxLength(8_000);
            entity.Property(item => item.Status).HasMaxLength(30).HasDefaultValue(MovieHierarchyStatuses.Planned).IsRequired();
            entity.HasIndex(item => new { item.MovieActId, item.Sequence }).IsUnique();
            entity.HasOne(item => item.MovieAct).WithMany(item => item.Sequences).HasForeignKey(item => item.MovieActId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieSoundtrackCue>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Title).HasMaxLength(160).IsRequired();
            entity.Property(item => item.NarrativeIntent).HasMaxLength(2_000);
            entity.Property(item => item.Mood).HasMaxLength(80).IsRequired();
            entity.Property(item => item.ApprovalState).HasMaxLength(30).IsRequired();
            entity.Property(item => item.ActStartSeconds).HasPrecision(12, 3).IsRequired();
            entity.Property(item => item.SceneStartSeconds).HasPrecision(12, 3).IsRequired();
            entity.Property(item => item.TimelineStartSeconds).HasPrecision(12, 3).IsRequired();
            entity.Property(item => item.DurationSeconds).HasPrecision(12, 3).IsRequired();
            entity.HasIndex(item => new { item.MovieProjectId, item.Sequence }).IsUnique();
            entity.HasIndex(item => new { item.MovieProjectId, item.TimelineStartSeconds });
            entity.HasIndex(item => new { item.MovieSceneId, item.SceneStartSeconds });
            entity.HasOne(item => item.MovieProject).WithMany(item => item.SoundtrackCues).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieAct).WithMany(item => item.SoundtrackCues).HasForeignKey(item => item.MovieActId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.MovieScene).WithMany(item => item.SoundtrackCues).HasForeignKey(item => item.MovieSceneId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<MovieSoundtrackCueVersion>().WithMany().HasForeignKey(item => item.ApprovedVersionId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieSoundtrackCueVersion>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Label).HasMaxLength(160).IsRequired();
            entity.Property(item => item.ArrangementIntent).HasMaxLength(4_000);
            entity.Property(item => item.Mood).HasMaxLength(80).IsRequired();
            entity.Property(item => item.ApprovalState).HasMaxLength(30).IsRequired();
            entity.Property(item => item.ReviewNote).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieSoundtrackCueId, item.VersionNumber }).IsUnique();
            entity.HasIndex(item => new { item.MovieSoundtrackCueId, item.ApprovalState });
            entity.HasOne(item => item.Cue).WithMany(item => item.Versions).HasForeignKey(item => item.MovieSoundtrackCueId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(item => item.ReviewedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieSoundtrackCueVersionReview>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Decision).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Comment).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieSoundtrackCueVersionId, item.CreatedAt });
            entity.HasOne(item => item.Version).WithMany(item => item.Reviews).HasForeignKey(item => item.MovieSoundtrackCueVersionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.ReviewedByUser).WithMany().HasForeignKey(item => item.ReviewedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieSoundtrackAudioAssetProvenance>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.AssetType).HasMaxLength(30).IsRequired();
            entity.Property(item => item.MimeType).HasMaxLength(160).IsRequired();
            entity.Property(item => item.AssetMetadataJson).HasMaxLength(4_000);
            entity.HasIndex(item => item.MovieSoundtrackCueVersionId).IsUnique();
            entity.HasIndex(item => item.AssetId);
            entity.HasOne(item => item.CueVersion).WithOne(item => item.AudioAssetProvenance).HasForeignKey<MovieSoundtrackAudioAssetProvenance>(item => item.MovieSoundtrackCueVersionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.StoredFile).WithMany().HasForeignKey(item => item.StoredFileId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieSoundtrackDuckingIntent>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.TargetLane).HasMaxLength(40).IsRequired();
            entity.Property(item => item.StartOffsetSeconds).HasPrecision(12, 3).IsRequired();
            entity.Property(item => item.EndOffsetSeconds).HasPrecision(12, 3).IsRequired();
            entity.Property(item => item.DuckDecibels).HasPrecision(8, 3).IsRequired();
            entity.Property(item => item.Rationale).HasMaxLength(500);
            entity.HasIndex(item => new { item.MovieSoundtrackCueId, item.StartOffsetSeconds });
            entity.HasOne(item => item.Cue).WithMany(item => item.DuckingIntents).HasForeignKey(item => item.MovieSoundtrackCueId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<MovieStory>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Premise).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.Logline).HasMaxLength(2_000).IsRequired();
            entity.Property(item => item.Synopsis).HasMaxLength(20_000).IsRequired();
            entity.Property(item => item.Treatment).HasMaxLength(40_000).IsRequired();
            entity.Property(item => item.ApprovalState).HasMaxLength(30).IsRequired();
            entity.HasIndex(item => item.MovieProjectId).IsUnique();
            entity.HasIndex(item => new { item.WorkspaceId, item.UpdatedAt });
            entity.HasOne(item => item.MovieProject).WithOne().HasForeignKey<MovieStory>(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieStoryRevision>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Premise).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.Logline).HasMaxLength(2_000).IsRequired();
            entity.Property(item => item.Synopsis).HasMaxLength(20_000).IsRequired();
            entity.Property(item => item.Treatment).HasMaxLength(40_000).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Authorship).HasMaxLength(30).IsRequired();
            entity.Property(item => item.ChangeSummary).HasMaxLength(2_000);
            entity.Property(item => item.RejectionReason).HasMaxLength(2_000);
            entity.HasIndex(item => new { item.MovieStoryId, item.RevisionNumber }).IsUnique();
            entity.HasIndex(item => new { item.MovieStoryId, item.Status });
            entity.HasOne(item => item.MovieStory).WithMany(item => item.Revisions).HasForeignKey(item => item.MovieStoryId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieScreenplayScene>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.SceneIdentifier).HasMaxLength(80).IsRequired();
            entity.Property(item => item.Slugline).HasMaxLength(500).IsRequired();
            entity.Property(item => item.Synopsis).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieStoryRevisionId, item.Ordinal }).IsUnique();
            entity.HasIndex(item => new { item.MovieStoryRevisionId, item.SceneIdentifier }).IsUnique();
            entity.HasIndex(item => item.MovieSceneId);
            entity.HasOne(item => item.Revision).WithMany(item => item.Scenes).HasForeignKey(item => item.MovieStoryRevisionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieScene).WithMany().HasForeignKey(item => item.MovieSceneId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieScreenplayElement>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ElementType).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Content).HasMaxLength(20_000).IsRequired();
            entity.Property(item => item.CharacterName).HasMaxLength(160);
            entity.Property(item => item.Parenthetical).HasMaxLength(500);
            entity.HasIndex(item => new { item.MovieScreenplaySceneId, item.Ordinal }).IsUnique();
            entity.HasOne(item => item.Scene).WithMany(item => item.Elements).HasForeignKey(item => item.MovieScreenplaySceneId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieContinuityGuide>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.VisualLanguage).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.CameraLanguage).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.ColorAndLighting).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.SoundAndNarration).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.ContinuityRules).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.ReferenceAssetIdsJson).HasMaxLength(20_000);
            entity.Property(item => item.CurrentRevisionNumber).IsRequired();
            entity.Property(item => item.CinematographyIntent).HasMaxLength(30);
            entity.Property(item => item.CinematographyBibleReferencesJson).HasMaxLength(20_000);
            entity.HasIndex(item => item.MovieProjectId).IsUnique();
            entity.HasOne(item => item.MovieProject).WithOne(item => item.Guide).HasForeignKey<MovieContinuityGuide>(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieGuideRevision>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.StoryBibleJson).HasMaxLength(50_000).IsRequired();
            entity.Property(item => item.CharacterBibleReferencesJson).HasMaxLength(50_000).IsRequired();
            entity.Property(item => item.WorldBibleReferencesJson).HasMaxLength(50_000).IsRequired();
            entity.Property(item => item.VisualBibleJson).HasMaxLength(50_000).IsRequired();
            entity.Property(item => item.CinematographyBibleJson).HasMaxLength(50_000).IsRequired();
            entity.Property(item => item.AudioBibleJson).HasMaxLength(50_000).IsRequired();
            entity.Property(item => item.ContinuityBibleJson).HasMaxLength(50_000).IsRequired();
            entity.HasIndex(item => new { item.MovieContinuityGuideId, item.RevisionNumber }).IsUnique();
            entity.HasIndex(item => new { item.MovieContinuityGuideId, item.Status });
            entity.HasOne(item => item.Guide).WithMany(item => item.Revisions).HasForeignKey(item => item.MovieContinuityGuideId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.LockedByUser).WithMany().HasForeignKey(item => item.LockedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieScene>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Title).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Summary).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.ContinuityNotes).HasMaxLength(4_000);
            entity.Property(item => item.Narration).HasMaxLength(8_000);
            entity.Property(item => item.Dialogue).HasMaxLength(8_000);
            entity.Property(item => item.Status).HasMaxLength(30).HasDefaultValue(MovieHierarchyStatuses.Planned).IsRequired();
            entity.HasIndex(item => item.MovieSequenceId);
            entity.HasIndex(item => new { item.MovieSequenceId, item.Sequence }).IsUnique();
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Scenes).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieSequence).WithMany(item => item.Scenes).HasForeignKey(item => item.MovieSequenceId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieCharacter>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Role).HasMaxLength(160);
            entity.Property(item => item.Description).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.Appearance).HasMaxLength(4_000);
            entity.Property(item => item.PhysicalDescription).HasMaxLength(4_000);
            entity.Property(item => item.Wardrobe).HasMaxLength(4_000);
            entity.Property(item => item.VoiceReference).HasMaxLength(4_000);
            entity.Property(item => item.CastVoiceId).HasMaxLength(100);
            entity.Property(item => item.SpeechLanguage).HasMaxLength(16);
            entity.Property(item => item.SpeechDialect).HasMaxLength(64);
            entity.Property(item => item.PersonalityAndStoryNotes).HasMaxLength(8_000);
            entity.Property(item => item.VoiceAndPerformance).HasMaxLength(4_000);
            entity.Property(item => item.ContinuityNotes).HasMaxLength(4_000);
            entity.HasIndex(item => item.MovieProjectId);
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Characters).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.ReferenceAsset).WithMany().HasForeignKey(item => item.ReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieCharacterProductionSheet>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.HasIndex(item => item.MovieCharacterId).IsUnique();
            entity.HasIndex(item => new { item.MovieCharacterId, item.UpdatedAt });
            entity.HasOne(item => item.Character).WithOne(item => item.ProductionSheet).HasForeignKey<MovieCharacterProductionSheet>(item => item.MovieCharacterId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.ApprovedByUser).WithMany().HasForeignKey(item => item.ApprovedByUserId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.LockedByUser).WithMany().HasForeignKey(item => item.LockedByUserId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieCharacterProductionSheetVersion>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.ProvenanceJson).HasMaxLength(20_000).IsRequired();
            entity.Property(item => item.ProvenanceHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(item => new { item.MovieCharacterProductionSheetId, item.VersionNumber }).IsUnique();
            entity.HasIndex(item => item.CanonicalIdentityFaceAssetId);
            entity.HasOne(item => item.Sheet).WithMany(item => item.Versions).HasForeignKey(item => item.MovieCharacterProductionSheetId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.CanonicalIdentityFaceAsset).WithMany().HasForeignKey(item => item.CanonicalIdentityFaceAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.BodyReferenceAsset).WithMany().HasForeignKey(item => item.BodyReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.FrontReferenceAsset).WithMany().HasForeignKey(item => item.FrontReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.SideReferenceAsset).WithMany().HasForeignKey(item => item.SideReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.BackReferenceAsset).WithMany().HasForeignKey(item => item.BackReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ApprovedByUser).WithMany().HasForeignKey(item => item.ApprovedByUserId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.LockedByUser).WithMany().HasForeignKey(item => item.LockedByUserId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieCharacterProductionSheetLook>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Key).HasMaxLength(120).IsRequired();
            entity.Property(item => item.Name).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Wardrobe).HasMaxLength(4_000);
            entity.Property(item => item.Appearance).HasMaxLength(4_000);
            entity.Property(item => item.ReferenceNotes).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieCharacterProductionSheetVersionId, item.Key }).IsUnique();
            entity.HasIndex(item => item.ReferenceAssetId);
            entity.HasOne(item => item.Version).WithMany(item => item.Looks).HasForeignKey(item => item.MovieCharacterProductionSheetVersionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.ReferenceAsset).WithMany().HasForeignKey(item => item.ReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieCharacterState>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Key).HasMaxLength(120).IsRequired();
            entity.Property(item => item.Label).HasMaxLength(160);
            entity.Property(item => item.Wardrobe).HasMaxLength(4_000);
            entity.Property(item => item.AgeOrTimeState).HasMaxLength(1_000);
            entity.Property(item => item.Appearance).HasMaxLength(4_000);
            entity.Property(item => item.InjuryOrCondition).HasMaxLength(4_000);
            entity.Property(item => item.LocationOrStoryState).HasMaxLength(4_000);
            entity.Property(item => item.ContinuityNotes).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieCharacterId, item.Key }).IsUnique();
            entity.HasOne(item => item.Character).WithMany(item => item.States).HasForeignKey(item => item.MovieCharacterId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieCharacterReferenceAsset>(entity =>
        {
            entity.HasKey(item => new { item.MovieCharacterId, item.AssetId });
            entity.Property(item => item.Label).HasMaxLength(160);
            entity.Property(item => item.SortOrder).IsRequired();
            entity.HasIndex(item => new { item.MovieCharacterId, item.SortOrder });
            entity.HasIndex(item => item.AssetId);
            entity.HasOne(item => item.Character).WithMany(item => item.ReferenceAssets).HasForeignKey(item => item.MovieCharacterId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieCharacterRelationship>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.RelationshipType).HasMaxLength(120).IsRequired();
            entity.Property(item => item.Notes).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieCharacterId, item.RelatedCharacterId, item.RelationshipType }).IsUnique();
            entity.HasOne(item => item.Character).WithMany(item => item.Relationships).HasForeignKey(item => item.MovieCharacterId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.RelatedCharacter).WithMany().HasForeignKey(item => item.RelatedCharacterId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieCharacterContinuityLock>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.FieldKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.LockedValue).HasMaxLength(8_000).IsRequired();
            entity.HasIndex(item => new { item.MovieCharacterId, item.MovieCharacterStateId, item.FieldKey }).IsUnique();
            entity.HasIndex(item => item.ApprovedByUserId);
            entity.HasOne(item => item.Character).WithMany(item => item.ContinuityLocks).HasForeignKey(item => item.MovieCharacterId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.CharacterState).WithMany(item => item.ContinuityLocks).HasForeignKey(item => item.MovieCharacterStateId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.ApprovedByUser).WithMany().HasForeignKey(item => item.ApprovedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieCharacterContinuitySnapshot>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.SnapshotJson).HasMaxLength(60_000).IsRequired();
            entity.Property(item => item.SnapshotHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(item => new { item.MovieProjectId, item.MovieSceneId, item.MovieShotId, item.Version }).IsUnique();
            entity.HasIndex(item => new { item.MovieProjectId, item.CreatedAt });
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieScene).WithMany().HasForeignKey(item => item.MovieSceneId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieShot).WithMany().HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieLocation>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.VisualContinuityNotes).HasMaxLength(4_000);
            entity.HasIndex(item => item.MovieProjectId);
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Locations).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.ReferenceAsset).WithMany().HasForeignKey(item => item.ReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieLocationGeographySheet>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasMaxLength(20).IsRequired();
            entity.Property(item => item.EstablishingReferenceNotes).HasMaxLength(2_000);
            entity.Property(item => item.WideThreeQuarterReferenceNotes).HasMaxLength(2_000);
            entity.Property(item => item.EntrancesExitsJson).HasMaxLength(MovieLocationGeographyLimits.MaxSheetJsonLength).IsRequired();
            entity.Property(item => item.WindowsJson).HasMaxLength(MovieLocationGeographyLimits.MaxSheetJsonLength).IsRequired();
            entity.Property(item => item.PathsJson).HasMaxLength(MovieLocationGeographyLimits.MaxSheetJsonLength).IsRequired();
            entity.Property(item => item.MajorObjectsJson).HasMaxLength(MovieLocationGeographyLimits.MaxSheetJsonLength).IsRequired();
            entity.Property(item => item.LightSourcesJson).HasMaxLength(MovieLocationGeographyLimits.MaxSheetJsonLength).IsRequired();
            entity.Property(item => item.OrientationAnchorsJson).HasMaxLength(MovieLocationGeographyLimits.MaxSheetJsonLength).IsRequired();
            entity.Property(item => item.WorldBibleJson).HasMaxLength(MovieLocationGeographyLimits.MaxSheetJsonLength);
            entity.Property(item => item.VisualBibleJson).HasMaxLength(MovieLocationGeographyLimits.MaxSheetJsonLength);
            entity.Property(item => item.ContinuitySnapshotHash).HasMaxLength(64);
            entity.HasIndex(item => item.MovieLocationId).IsUnique();
            entity.HasIndex(item => new { item.Status, item.UpdatedAt });
            entity.HasOne(item => item.Location).WithOne(item => item.GeographySheet).HasForeignKey<MovieLocationGeographySheet>(item => item.MovieLocationId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.EstablishingReferenceAsset).WithMany().HasForeignKey(item => item.EstablishingReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.WideThreeQuarterReferenceAsset).WithMany().HasForeignKey(item => item.WideThreeQuarterReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.ApprovedByUser).WithMany().HasForeignKey(item => item.ApprovedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieLocationGeographyVariant>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(20).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(2_000);
            entity.Property(item => item.TimeOfDay).HasMaxLength(80);
            entity.Property(item => item.Weather).HasMaxLength(160);
            entity.Property(item => item.Lighting).HasMaxLength(2_000);
            entity.Property(item => item.ColorPalette).HasMaxLength(1_000);
            entity.Property(item => item.ContinuityNotes).HasMaxLength(2_000);
            entity.HasIndex(item => new { item.MovieLocationGeographySheetId, item.VersionNumber }).IsUnique();
            entity.HasIndex(item => new { item.MovieLocationGeographySheetId, item.Status });
            entity.HasOne(item => item.Sheet).WithMany(item => item.Variants).HasForeignKey(item => item.MovieLocationGeographySheetId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.ReferenceAsset).WithMany().HasForeignKey(item => item.ReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.ApprovedByUser).WithMany().HasForeignKey(item => item.ApprovedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieSet>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.EnvironmentType).HasMaxLength(40).IsRequired();
            entity.Property(item => item.VisualDescription).HasMaxLength(4_000);
            entity.Property(item => item.TimeOfDay).HasMaxLength(80);
            entity.Property(item => item.Weather).HasMaxLength(160);
            entity.Property(item => item.ContinuityNotes).HasMaxLength(4_000);
            entity.HasIndex(item => item.MovieProjectId);
            entity.HasIndex(item => item.MovieLocationId);
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Sets).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieLocation).WithMany().HasForeignKey(item => item.MovieLocationId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.ReferenceAsset).WithMany().HasForeignKey(item => item.ReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieSetVariation>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(160).IsRequired();
            entity.Property(item => item.VisualDescription).HasMaxLength(4_000);
            entity.Property(item => item.TimeOfDay).HasMaxLength(80);
            entity.Property(item => item.Weather).HasMaxLength(160);
            entity.Property(item => item.Lighting).HasMaxLength(2_000);
            entity.Property(item => item.ContinuityNotes).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieSetId, item.Name }).IsUnique();
            entity.HasIndex(item => new { item.MovieSetId, item.IsDefault });
            entity.HasOne(item => item.MovieSet).WithMany(item => item.Variations).HasForeignKey(item => item.MovieSetId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.ReferenceAsset).WithMany().HasForeignKey(item => item.ReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieProp>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.Category).HasMaxLength(80);
            entity.Property(item => item.ContinuityNotes).HasMaxLength(4_000);
            entity.HasIndex(item => item.MovieProjectId);
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Props).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.ReferenceAsset).WithMany().HasForeignKey(item => item.ReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MoviePropBible>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.IdentityKey).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Role).HasMaxLength(160);
            entity.Property(item => item.VisualIdentity).HasMaxLength(8_000);
            entity.Property(item => item.ContinuityRules).HasMaxLength(8_000);
            entity.Property(item => item.ApprovalState).HasMaxLength(30).IsRequired();
            entity.HasIndex(item => new { item.MovieProjectId, item.MoviePropId }).IsUnique();
            entity.HasIndex(item => new { item.MovieProjectId, item.ApprovalState });
            entity.HasOne(item => item.MovieProject).WithMany(item => item.PropBibles).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieProp).WithOne(item => item.PropBible).HasForeignKey<MoviePropBible>(item => item.MoviePropId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.ApprovedByUser).WithMany().HasForeignKey(item => item.ApprovedByUserId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.LockedByUser).WithMany().HasForeignKey(item => item.LockedByUserId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MoviePropBibleReference>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Role).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Notes).HasMaxLength(2_000);
            entity.Property(item => item.ProvenanceJson).HasMaxLength(4_000).IsRequired();
            entity.HasIndex(item => new { item.MoviePropBibleId, item.AssetId, item.Role }).IsUnique();
            entity.HasOne(item => item.PropBible).WithMany(item => item.References).HasForeignKey(item => item.MoviePropBibleId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MoviePropBibleVariant>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Key).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Label).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(4_000);
            entity.Property(item => item.State).HasMaxLength(160);
            entity.Property(item => item.VisualNotes).HasMaxLength(4_000);
            entity.Property(item => item.ProvenanceJson).HasMaxLength(4_000).IsRequired();
            entity.HasIndex(item => new { item.MoviePropBibleId, item.Key }).IsUnique();
            entity.HasOne(item => item.PropBible).WithMany(item => item.Variants).HasForeignKey(item => item.MoviePropBibleId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.ReferenceAsset).WithMany().HasForeignKey(item => item.ReferenceAssetId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MoviePropBibleVersion>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.IdentityKey).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Role).HasMaxLength(160);
            entity.Property(item => item.VisualIdentity).HasMaxLength(8_000);
            entity.Property(item => item.ContinuityRules).HasMaxLength(8_000);
            entity.Property(item => item.ReferencesJson).HasMaxLength(30_000).IsRequired();
            entity.Property(item => item.VariantsJson).HasMaxLength(30_000).IsRequired();
            entity.Property(item => item.UsagesJson).HasMaxLength(40_000).IsRequired();
            entity.Property(item => item.ProvenanceJson).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.ContentHash).HasMaxLength(64).IsRequired();
            entity.Property(item => item.ReviewReason).HasMaxLength(2_000);
            entity.HasIndex(item => new { item.MoviePropBibleId, item.VersionNumber }).IsUnique();
            entity.HasIndex(item => new { item.MoviePropBibleId, item.Status });
            entity.HasOne(item => item.PropBible).WithMany(item => item.Versions).HasForeignKey(item => item.MoviePropBibleId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ReviewedByUser).WithMany().HasForeignKey(item => item.ReviewedByUserId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.LockedByUser).WithMany().HasForeignKey(item => item.LockedByUserId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieWorldReference>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Kind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(4_000);
            entity.Property(item => item.TagsJson).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieProjectId, item.Kind });
            entity.HasOne(item => item.MovieProject).WithMany(item => item.WorldReferences).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieWorldReferenceLink>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.EntityType).HasMaxLength(40).IsRequired();
            entity.Property(item => item.Role).HasMaxLength(120);
            entity.HasIndex(item => new { item.MovieWorldReferenceId, item.EntityType, item.EntityId }).IsUnique();
            entity.HasIndex(item => new { item.MovieProjectId, item.EntityType, item.EntityId });
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Reference).WithMany(item => item.Links).HasForeignKey(item => item.MovieWorldReferenceId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieWorldUsage>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.EntityType).HasMaxLength(40).IsRequired();
            entity.Property(item => item.Role).HasMaxLength(120);
            entity.HasIndex(item => new { item.MovieSceneId, item.MovieShotId, item.EntityType, item.EntityId }).IsUnique();
            entity.HasIndex(item => new { item.MovieProjectId, item.EntityType, item.EntityId });
            entity.HasOne(item => item.MovieProject).WithMany(item => item.WorldUsages).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieScene).WithMany().HasForeignKey(item => item.MovieSceneId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieShot).WithMany().HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieContinuityFact>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ScopeType).HasMaxLength(40).IsRequired();
            entity.Property(item => item.FactKey).HasMaxLength(160).IsRequired();
            entity.Property(item => item.FactValue).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.Notes).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieProjectId, item.ScopeType, item.ScopeId, item.FactKey });
            entity.HasOne(item => item.MovieProject).WithMany(item => item.ContinuityFacts).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieContinuityLock>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.EntityType).HasMaxLength(40).IsRequired();
            entity.Property(item => item.FieldName).HasMaxLength(160).IsRequired();
            entity.Property(item => item.LockedValue).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.Strength).HasMaxLength(20).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieProjectId, item.EntityType, item.EntityId, item.FieldName, item.ReleasedAt });
            entity.HasOne(item => item.MovieProject).WithMany(item => item.ContinuityLocks).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieShot>(entity =>
        {
            entity.Property(shot => shot.Title).HasMaxLength(MovieShot.MaxTitleLength);
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ProductionStage).HasMaxLength(40).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(8_000).IsRequired();
            entity.Property(item => item.Purpose).HasMaxLength(2_000);
            entity.Property(item => item.Subjects).HasMaxLength(4_000);
            entity.Property(item => item.SubjectCharacterIdsJson).HasMaxLength(8_000);
            entity.Property(item => item.LocationSet).HasMaxLength(2_000);
            entity.Property(item => item.NarrativeImportance).HasMaxLength(20);
            entity.Property(item => item.ProductionComplexityJson).HasMaxLength(20_000);
            entity.Property(item => item.QualityRequirementsJson).HasMaxLength(24_000);
            entity.Property(item => item.ContinuitySensitivity).HasMaxLength(20);
            entity.Property(item => item.UpscaleSuitability).HasMaxLength(20);
            entity.Property(item => item.TargetOutputRequirementsJson).HasMaxLength(20_000);
            entity.Property(item => item.ProductionRequirements).HasMaxLength(4_000);
            entity.Property(item => item.ContinuityReferences).HasMaxLength(4_000);
            entity.Property(item => item.CameraAndFraming).HasMaxLength(2_000);
            entity.Property(item => item.CameraMotion).HasMaxLength(2_000);
            entity.Property(item => item.ScreenDirectionJson).HasMaxLength(8_000);
            entity.Property(item => item.CinematographyJson).HasMaxLength(20_000);
            entity.Property(item => item.Narration).HasMaxLength(8_000);
            entity.Property(item => item.Dialogue).HasMaxLength(8_000);
            entity.Property(item => item.VisualContinuityNotes).HasMaxLength(4_000);
            entity.Property(item => item.ImportanceOverride).HasMaxLength(30);
            entity.Property(item => item.Status).HasMaxLength(30).HasDefaultValue(MovieShotStatuses.Planned).IsRequired();
            entity.HasIndex(item => item.SelectedTakeId);
            entity.HasIndex(item => item.FinalTakeId);
            entity.HasIndex(item => item.SelectedKeyframeVersionId);
            entity.HasIndex(item => new { item.MovieSceneId, item.Sequence }).IsUnique();
            entity.HasOne(item => item.Scene).WithMany(item => item.Shots).HasForeignKey(item => item.MovieSceneId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.SelectedTake).WithMany().HasForeignKey(item => item.SelectedTakeId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.FinalTake).WithMany().HasForeignKey(item => item.FinalTakeId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.SelectedKeyframeVersion).WithMany().HasForeignKey(item => item.SelectedKeyframeVersionId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieProductionComplexityAssessment>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Source).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ProfileJson).HasMaxLength(30_000).IsRequired();
            entity.Property(item => item.OverallBand).HasMaxLength(20).IsRequired();
            entity.Property(item => item.CreatedByUserId).IsRequired();
            entity.HasIndex(item => new { item.MovieShotId, item.Version }).IsUnique();
            entity.HasIndex(item => new { item.MovieShotId, item.CreatedAt });
            entity.HasOne(item => item.MovieShot).WithMany(item => item.ProductionComplexityAssessments).HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieTake>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Label).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(30).HasDefaultValue(MovieTakeStatuses.Draft).IsRequired();
            entity.Property(item => item.QualityLevel).HasMaxLength(20).HasDefaultValue(MovieQualityLevels.Standard).IsRequired();
            entity.Property(item => item.Notes).HasMaxLength(4_000);
            entity.Property(item => item.MetadataJson).HasMaxLength(20_000);
            entity.HasIndex(item => new { item.MovieShotId, item.VersionNumber }).IsUnique();
            entity.HasIndex(item => new { item.MovieShotId, item.Status });
            entity.HasOne(item => item.MovieShot).WithMany(item => item.Takes).HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieClip).WithMany().HasForeignKey(item => item.MovieClipId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.GenerationJob).WithMany().HasForeignKey(item => item.GenerationJobId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.MovieProductionVersion).WithOne(item => item.ResultingTake).HasForeignKey<MovieTake>(item => item.MovieProductionVersionId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieTakeApproval>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Decision).HasMaxLength(20).IsRequired();
            entity.Property(item => item.Comment).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieTakeId, item.CreatedAt });
            entity.HasOne(item => item.MovieTake).WithMany(item => item.Approvals).HasForeignKey(item => item.MovieTakeId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.User).WithMany().HasForeignKey(item => item.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieTakeSelect>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Label).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(30).HasDefaultValue(MovieTakeSelectStatuses.Draft).IsRequired();
            entity.Property(item => item.Notes).HasMaxLength(4_000);
            entity.Property(item => item.ProvenanceJson).HasMaxLength(20_000).IsRequired();
            entity.Property(item => item.ReviewNote).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieTakeId, item.SelectNumber }).IsUnique();
            entity.HasIndex(item => new { item.MovieTakeId, item.Status });
            entity.HasIndex(item => item.CreatedByUserId);
            entity.ToTable("MovieTakeSelects", table =>
            {
                table.HasCheckConstraint("CK_MovieTakeSelects_Range", "\"StartMilliseconds\" >= 0 AND \"EndMilliseconds\" > \"StartMilliseconds\"");
            });
            entity.HasOne(item => item.MovieTake).WithMany(item => item.Selects).HasForeignKey(item => item.MovieTakeId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ReviewedByUser).WithMany().HasForeignKey(item => item.ReviewedByUserId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieAccountVoice>(entity =>
        {
            entity.ToTable("MovieAccountVoices");
            entity.HasKey(v => v.Id);
            entity.Property(v => v.Name).HasMaxLength(100);
            entity.HasIndex(v => new { v.UserId, v.CreatedAt });
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(v => v.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(v => v.Job).WithMany().HasForeignKey(v => v.JobId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieSpeechSettings>(entity =>
        {
            entity.ToTable("MovieSpeechSettings");
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Revision).IsConcurrencyToken();
        });
        builder.Entity<MovieShot>().Property(item => item.NativeSpeechApproval).HasMaxLength(64);
        builder.Entity<MovieDialogueLine>(entity =>
        {
            entity.Ignore(item => item.Project);
            entity.HasOne(item => item.MovieShot).WithMany().HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.Cascade);
            entity.HasIndex(item => new { item.MovieShotId, item.Sequence }).IsUnique();
            entity.ToTable(t => t.HasCheckConstraint("CK_MovieDialogueLines_Source", "((\"MovieClipId\" IS NULL) <> (\"MovieShotId\" IS NULL))"));
            entity.HasKey(item => item.Id);
            entity.Property(item => item.SpeakerName).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Language).HasMaxLength(16).IsRequired();
            entity.Property(item => item.Text).HasMaxLength(10_000).IsRequired();
            entity.Property(item => item.DeliveryNotes).HasMaxLength(2_000);
            entity.Property(item => item.Status).HasMaxLength(30).HasDefaultValue(MovieDialogueLineStatuses.Draft).IsRequired();
            entity.HasIndex(item => new { item.MovieClipId, item.Sequence }).IsUnique();
            entity.HasIndex(item => new { item.MovieClipId, item.Status });
            entity.HasIndex(item => item.SelectedTakeId);
            entity.HasOne(item => item.MovieClip).WithMany(item => item.DialogueLines).HasForeignKey(item => item.MovieClipId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieCharacter).WithMany().HasForeignKey(item => item.MovieCharacterId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.SelectedTake).WithMany().HasForeignKey(item => item.SelectedTakeId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieDialogueTake>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Label).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(30).HasDefaultValue(MovieDialogueTakeStatuses.Planned).IsRequired();
            entity.Property(item => item.MetadataJson).HasMaxLength(20_000);
            entity.Property(item => item.UsageMetadataJson).HasMaxLength(20_000);
            entity.HasIndex(item => new { item.MovieDialogueLineId, item.VersionNumber }).IsUnique();
            entity.HasIndex(item => new { item.MovieClipId, item.Status });
            entity.HasIndex(item => item.GenerationJobId);
            entity.HasIndex(item => item.AssetId);
            entity.HasOne(item => item.DialogueLine).WithMany(item => item.Takes).HasForeignKey(item => item.MovieDialogueLineId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieClip).WithMany().HasForeignKey(item => item.MovieClipId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.GenerationJob).WithMany().HasForeignKey(item => item.GenerationJobId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.StoredFile).WithMany().HasForeignKey(item => item.StoredFileId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieDialogueTakeApproval>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Decision).HasMaxLength(20).IsRequired();
            entity.Property(item => item.Comment).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieDialogueTakeId, item.CreatedAt });
            entity.HasOne(item => item.Take).WithMany(item => item.Approvals).HasForeignKey(item => item.MovieDialogueTakeId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.User).WithMany().HasForeignKey(item => item.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieTakeUpscaleAudit>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.TargetMasterResolution).HasMaxLength(20).IsRequired();
            entity.Property(item => item.SourceResolution).HasMaxLength(20);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.EligibilityCode).HasMaxLength(60).IsRequired();
            entity.Property(item => item.OutcomeNote).HasMaxLength(500);
            entity.Property(item => item.WasSelected).IsRequired();
            entity.Property(item => item.WasFinal).IsRequired();
            entity.HasIndex(item => new { item.MovieTakeId, item.CreatedAt });
            entity.HasIndex(item => new { item.MovieProjectId, item.CreatedAt });
            entity.HasIndex(item => new { item.MovieTakeId, item.TargetMasterResolution })
                .IsUnique()
                .HasDatabaseName("UX_MovieTakeUpscaleAudit_Active")
                .HasFilter("\"Status\" IN ('PendingExecution', 'Completed')");
            entity.HasOne(item => item.MovieTake).WithMany(item => item.UpscaleAudits).HasForeignKey(item => item.MovieTakeId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.RequestedByUser).WithMany().HasForeignKey(item => item.RequestedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieRegenerationRequest>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.TargetType).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ActionType).HasMaxLength(80).IsRequired();
            entity.Property(item => item.RequestedStage).HasMaxLength(40).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(2_000).IsRequired();
            entity.Property(item => item.ChangedInputsJson).HasMaxLength(20_000).IsRequired();
            entity.Property(item => item.CompositionJson).HasMaxLength(20_000).IsRequired();
            entity.Property(item => item.CostEstimateJson).HasMaxLength(20_000);
            entity.Property(item => item.Status).HasMaxLength(40).IsRequired();
            entity.Property(item => item.EstimatedProviderCostUsd).HasPrecision(18, 8);
            entity.HasIndex(item => new { item.MovieShotId, item.CreatedAt });
            entity.HasIndex(item => item.GenerationJobId);
            entity.HasIndex(item => item.SourceVersionId);
            entity.HasOne(item => item.MovieShot).WithMany(item => item.RegenerationRequests).HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.SourceVersion).WithMany().HasForeignKey(item => item.SourceVersionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ConfirmedByUser).WithMany().HasForeignKey(item => item.ConfirmedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.GenerationJob).WithMany().HasForeignKey(item => item.GenerationJobId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.ResultingProductionVersion).WithMany().HasForeignKey(item => item.ResultingProductionVersionId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.ResultingTake).WithMany().HasForeignKey(item => item.ResultingTakeId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieProductionVersion>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Stage).HasMaxLength(40).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Label).HasMaxLength(160);
            entity.Property(item => item.CompositionJson).HasMaxLength(20_000).IsRequired();
            entity.Property(item => item.RegenerationMetadataJson).HasMaxLength(8_000);
            entity.Property(item => item.StageProvenanceJson).HasMaxLength(20_000);
            entity.Property(item => item.ContinuitySnapshotReferenceJson).HasMaxLength(20_000);
            entity.Property(item => item.CinematographyReferenceJson).HasMaxLength(20_000);
            entity.Property(item => item.FirstFrameNotes).HasMaxLength(2_000);
            entity.Property(item => item.LastFrameNotes).HasMaxLength(2_000);
            entity.Property(item => item.RejectionReason).HasMaxLength(2_000);
            entity.Property(item => item.IsLocked).IsRequired();
            entity.HasIndex(item => new { item.MovieShotId, item.VersionNumber }).IsUnique();
            entity.HasIndex(item => new { item.MovieShotId, item.Stage, item.Status });
            entity.HasIndex(item => item.GenerationJobId);
            entity.HasIndex(item => item.AssetId);
            entity.HasIndex(item => item.FirstFrameAssetId);
            entity.HasIndex(item => item.LastFrameAssetId);
            entity.HasOne(item => item.MovieShot).WithMany(item => item.ProductionVersions).HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.SourceVersion).WithMany().HasForeignKey(item => item.SourceVersionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.GenerationJob).WithMany().HasForeignKey(item => item.GenerationJobId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.FirstFrameAsset).WithMany().HasForeignKey(item => item.FirstFrameAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.LastFrameAsset).WithMany().HasForeignKey(item => item.LastFrameAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ReviewedByUser).WithMany().HasForeignKey(item => item.ReviewedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.LockedByUser).WithMany().HasForeignKey(item => item.LockedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieProductionVersionAsset>(entity =>
        {
            entity.HasKey(item => new { item.MovieProductionVersionId, item.AssetId, item.Role });
            entity.Property(item => item.Role).HasMaxLength(40).IsRequired();
            entity.HasIndex(item => item.AssetId);
            entity.HasOne(item => item.MovieProductionVersion).WithMany(item => item.AssetReferences).HasForeignKey(item => item.MovieProductionVersionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieProductionStageTransition>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.FromStage).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ToStage).HasMaxLength(40).IsRequired();
            entity.Property(item => item.EventType).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(2_000);
            entity.Property(item => item.MetadataJson).HasMaxLength(8_000);
            entity.HasIndex(item => new { item.MovieShotId, item.CreatedAt });
            entity.HasIndex(item => item.MovieProductionVersionId);
            entity.HasIndex(item => item.GenerationJobId);
            entity.HasOne(item => item.MovieShot).WithMany(item => item.ProductionTransitions).HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieProductionVersion).WithMany(item => item.Transitions).HasForeignKey(item => item.MovieProductionVersionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.SourceVersion).WithMany().HasForeignKey(item => item.SourceVersionId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.GenerationJob).WithMany().HasForeignKey(item => item.GenerationJobId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.ActorUser).WithMany().HasForeignKey(item => item.ActorUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieProductionCheckpoint>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.State).HasMaxLength(30).IsRequired();
            entity.Property(item => item.SnapshotHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(item => item.MovieProjectId).IsUnique();
            entity.HasIndex(item => new { item.MovieProjectId, item.ObservedAt });
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(item => item.LastRecoveredByUserId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieReferenceReadinessOverrideAudit>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Source).HasMaxLength(80).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(2_000).IsRequired();
            entity.Property(item => item.BypassedItemKeysJson).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.EvaluationHash).HasMaxLength(64).IsRequired();
            entity.Property(item => item.ReadinessPercentage).IsRequired();
            entity.Property(item => item.CreatedAtUtc).IsRequired();
            entity.HasIndex(item => new { item.MovieShotId, item.CreatedAtUtc });
            entity.HasIndex(item => new { item.MovieProjectId, item.CreatedAtUtc });
            entity.HasIndex(item => item.EvaluationHash);
            entity.HasOne<MovieProject>().WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<MovieScene>().WithMany().HasForeignKey(item => item.MovieSceneId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<MovieShot>().WithMany().HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(item => item.RequestedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieClip>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.IdempotencyKey).HasMaxLength(80);
            entity.Property(item => item.PendingGenerationJobJson).HasColumnType("text");
            entity.Property(item => item.ProviderKey).HasMaxLength(80);
            entity.Property(item => item.ProviderClipId).HasMaxLength(240);
            entity.Property(item => item.MetadataJson).HasMaxLength(20_000);
            entity.Property(item => item.ContinuitySnapshotJson).HasMaxLength(100_000);
            entity.HasIndex(item => new { item.MovieProjectId, item.Status });
            entity.HasIndex(item => item.GenerationJobId);
            entity.HasIndex(item => new { item.IdempotencyUserId, item.IdempotencyKey })
                .IsUnique()
                .HasFilter("\"IdempotencyKey\" IS NOT NULL");
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Clips).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieScene).WithMany(item => item.Clips).HasForeignKey(item => item.MovieSceneId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.MovieShot).WithMany(item => item.Clips).HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.GenerationJob).WithMany().HasForeignKey(item => item.GenerationJobId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.StoredFile).WithMany().HasForeignKey(item => item.StoredFileId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieVideoProviderExecution>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ProviderKey).HasMaxLength(80).IsRequired();
            entity.Property(item => item.ProviderJobId).HasMaxLength(240);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.LastErrorCode).HasMaxLength(100);
            entity.HasIndex(item => item.GenerationJobId).IsUnique();
            entity.HasIndex(item => new { item.Status, item.NextPollAt });
            entity.HasIndex(item => item.MovieClipId);
            entity.HasOne(item => item.GenerationJob).WithMany().HasForeignKey(item => item.GenerationJobId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieClip).WithMany().HasForeignKey(item => item.MovieClipId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieFinalMaster>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.TargetProfile).HasMaxLength(40).IsRequired();
            entity.Property(item => item.State).HasMaxLength(40).IsRequired();
            entity.Property(item => item.StateReason).HasMaxLength(2_000);
            entity.Property(item => item.QcStatus).HasMaxLength(30).IsRequired();
            entity.Property(item => item.QcResultJson).HasMaxLength(20_000);
            entity.Property(item => item.ProvenanceJson).HasMaxLength(20_000);
            entity.HasIndex(item => new { item.MovieShotId, item.RequestedAt });
            entity.Property(item => item.SupersededByMasterId).IsConcurrencyToken();
            entity.HasIndex(item => new { item.SourceTakeId, item.TargetProfile, item.SupersededByMasterId });
            entity.HasIndex(item => new { item.SourceTakeId, item.TargetProfile })
                .HasDatabaseName("UX_MovieFinalMasters_ActiveTakeProfile")
                .IsUnique()
                .HasFilter("\"SupersededByMasterId\" IS NULL");
            entity.HasIndex(item => item.SourceAssetId);
            entity.HasIndex(item => item.OutputAssetId);
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieShot).WithMany().HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.SourceTake).WithMany().HasForeignKey(item => item.SourceTakeId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.SourceMovieClip).WithMany().HasForeignKey(item => item.SourceMovieClipId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.SourceAsset).WithMany().HasForeignKey(item => item.SourceAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.OutputAsset).WithMany().HasForeignKey(item => item.OutputAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.GenerationJob).WithMany().HasForeignKey(item => item.GenerationJobId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.SupersedesMaster).WithMany().HasForeignKey(item => item.SupersedesMasterId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.RequestedByUser).WithMany().HasForeignKey(item => item.RequestedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieAssembly>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.OutputFormat).HasMaxLength(20).IsRequired();
            entity.Property(item => item.ResolutionProfile).HasMaxLength(40).IsRequired();
            entity.Property(item => item.OutputWidth).IsRequired();
            entity.Property(item => item.OutputHeight).IsRequired();
            entity.Property(item => item.TimelineJson).HasMaxLength(100_000).IsRequired();
            entity.Property(item => item.AudioMixJson).HasMaxLength(40_000).IsRequired();
            entity.Property(item => item.CaptionsJson).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.IdempotencyKey).HasMaxLength(80);
            entity.Property(item => item.RequestFingerprint).HasMaxLength(64);
            entity.Property(item => item.ProvenanceJson).HasMaxLength(20_000);
            entity.Property(item => item.CheckpointJson).HasMaxLength(4_000);
            entity.Property(item => item.ProgressPercent).IsRequired();
            entity.Property(item => item.QcStatus).HasMaxLength(30).IsRequired();
            entity.Property(item => item.QcResultJson).HasMaxLength(20_000);
            entity.Property(item => item.LastErrorCode).HasMaxLength(120);
            entity.Property(item => item.MetadataJson).HasMaxLength(20_000);
            entity.HasIndex(item => new { item.MovieProjectId, item.CreatedAt });
            entity.HasIndex(item => new { item.MovieProjectId, item.IdempotencyKey }).IsUnique();
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Assemblies).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.GenerationJob).WithMany().HasForeignKey(item => item.GenerationJobId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.RequestedByUser).WithMany().HasForeignKey(item => item.RequestedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieTimeline>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.MovieProjectId).IsUnique();
            entity.HasIndex(item => item.CurrentRevisionId);
            entity.HasIndex(item => item.LockedRevisionId);
            entity.HasOne(item => item.MovieProject).WithOne().HasForeignKey<MovieTimeline>(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.CurrentRevision).WithMany().HasForeignKey(item => item.CurrentRevisionId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.LockedRevision).WithMany().HasForeignKey(item => item.LockedRevisionId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieTimelineRevision>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Label).HasMaxLength(160);
            entity.Property(item => item.ChangeSummary).HasMaxLength(2_000);
            entity.Property(item => item.CanonicalTimelineJson).HasMaxLength(1_000_000);
            entity.HasIndex(item => new { item.MovieTimelineId, item.RevisionNumber }).IsUnique();
            entity.HasIndex(item => new { item.MovieTimelineId, item.Status });
            entity.HasOne(item => item.Timeline).WithMany(item => item.Revisions).HasForeignKey(item => item.MovieTimelineId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.BaseRevision).WithMany(item => item.DerivedRevisions).HasForeignKey(item => item.BaseRevisionId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieTimelineTrack>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Kind).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Name).HasMaxLength(160);
            entity.HasIndex(item => new { item.MovieTimelineRevisionId, item.TrackNumber }).IsUnique();
            entity.HasOne(item => item.Revision).WithMany(item => item.Tracks).HasForeignKey(item => item.MovieTimelineRevisionId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieTimelineItem>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Kind).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Label).HasMaxLength(160);
            entity.Property(item => item.MetadataJson).HasMaxLength(20_000);
            entity.HasIndex(item => new { item.MovieTimelineTrackId, item.Sequence }).IsUnique();
            entity.HasIndex(item => item.SourceTakeId);
            entity.HasIndex(item => item.SourceSelectId);
            entity.HasIndex(item => item.SourceAssetId);
            entity.ToTable("MovieTimelineItems", table =>
            {
                table.HasCheckConstraint("CK_MovieTimelineItems_TimelineRange", "\"TimelineInMilliseconds\" >= 0 AND \"TimelineOutMilliseconds\" > \"TimelineInMilliseconds\"");
                table.HasCheckConstraint("CK_MovieTimelineItems_Duration", "\"DurationMilliseconds\" = \"TimelineOutMilliseconds\" - \"TimelineInMilliseconds\"");
            });
            entity.HasOne(item => item.Track).WithMany(item => item.Items).HasForeignKey(item => item.MovieTimelineTrackId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.SourceTake).WithMany().HasForeignKey(item => item.SourceTakeId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.SourceSelect).WithMany(item => item.TimelineItems).HasForeignKey(item => item.SourceSelectId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.SourceAsset).WithMany().HasForeignKey(item => item.SourceAssetId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieTimelineTransitionEdit>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Action).HasMaxLength(20).IsRequired();
            entity.Property(item => item.DecisionJson).HasMaxLength(40_000).IsRequired();
            entity.Property(item => item.ResultTimelineJson).HasMaxLength(100_000).IsRequired();
            entity.HasIndex(item => new { item.MovieProjectId, item.ResultTimelineVersion });
            entity.HasIndex(item => new { item.MovieTimelineId, item.DecisionId }).IsUnique();
            entity.HasOne(item => item.Timeline).WithMany().HasForeignKey(item => item.MovieTimelineId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieCaptionTrack>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Name).HasMaxLength(160).IsRequired();
            entity.Property(item => item.TrackType).HasMaxLength(20).IsRequired();
            entity.Property(item => item.Language).HasMaxLength(35).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(20).IsRequired();
            entity.Property(item => item.SourceFormat).HasMaxLength(10);
            entity.Property(item => item.SourceFileName).HasMaxLength(255);
            entity.HasIndex(item => new { item.MovieProjectId, item.Sequence }).IsUnique();
            entity.HasIndex(item => new { item.MovieProjectId, item.Language, item.IsDefault });
            entity.HasOne(item => item.MovieProject).WithMany(item => item.CaptionTracks).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieAssembly).WithMany(item => item.CaptionTracks).HasForeignKey(item => item.MovieAssemblyId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieCaptionCue>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Text).HasMaxLength(10_000).IsRequired();
            entity.Property(item => item.SpeakerName).HasMaxLength(160);
            entity.HasIndex(item => new { item.MovieCaptionTrackId, item.Sequence }).IsUnique();
            entity.HasIndex(item => new { item.MovieCaptionTrackId, item.StartMilliseconds, item.EndMilliseconds });
            entity.HasIndex(item => item.SpeakerCharacterId);
            entity.HasOne(item => item.MovieCaptionTrack).WithMany(item => item.Cues).HasForeignKey(item => item.MovieCaptionTrackId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.SpeakerCharacter).WithMany().HasForeignKey(item => item.SpeakerCharacterId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.MovieScene).WithMany().HasForeignKey(item => item.MovieSceneId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.MovieShot).WithMany().HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.MovieTake).WithMany().HasForeignKey(item => item.MovieTakeId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieTeamMember>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Role).HasMaxLength(40).IsRequired();
            entity.HasIndex(item => new { item.MovieProjectId, item.UserId }).IsUnique();
            entity.HasIndex(item => item.UserId);
            entity.HasOne(item => item.MovieProject).WithMany(item => item.TeamMembers).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.User).WithMany().HasForeignKey(item => item.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieTeamMemberPermission>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Permission).HasMaxLength(40).IsRequired();
            entity.HasIndex(item => new { item.MovieTeamMemberId, item.Permission }).IsUnique();
            entity.HasOne(item => item.MovieTeamMember).WithMany(item => item.PermissionOverrides).HasForeignKey(item => item.MovieTeamMemberId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MovieComment>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.TargetType).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Body).HasMaxLength(4_000).IsRequired();
            entity.HasIndex(item => new { item.MovieProjectId, item.TargetType, item.TargetId, item.CreatedAt });
            entity.HasIndex(item => item.AuthorUserId);
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Comments).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.AuthorUser).WithMany().HasForeignKey(item => item.AuthorUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ParentComment).WithMany().HasForeignKey(item => item.ParentCommentId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieCommentMention>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => new { item.CommentId, item.MentionedUserId }).IsUnique();
            entity.HasIndex(item => item.MentionedUserId);
            entity.HasOne(item => item.Comment).WithMany(item => item.Mentions).HasForeignKey(item => item.CommentId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MentionedUser).WithMany().HasForeignKey(item => item.MentionedUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieReview>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.TargetType).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.RequestNote).HasMaxLength(4_000);
            entity.Property(item => item.DecisionNote).HasMaxLength(4_000);
            entity.HasIndex(item => new { item.MovieProjectId, item.TargetType, item.TargetId, item.CreatedAt });
            entity.HasIndex(item => new { item.ReviewerUserId, item.Status });
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Reviews).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.RequestedByUser).WithMany().HasForeignKey(item => item.RequestedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ReviewerUser).WithMany().HasForeignKey(item => item.ReviewerUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieProductionAssignment>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.TargetType).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Title).HasMaxLength(200).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(4_000);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.HasIndex(item => new { item.MovieProjectId, item.Status, item.DueAt });
            entity.HasIndex(item => item.AssigneeUserId);
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Assignments).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.AssigneeUser).WithMany().HasForeignKey(item => item.AssigneeUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.AssignedByUser).WithMany().HasForeignKey(item => item.AssignedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieProductionCredit>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Role).HasMaxLength(40).IsRequired();
            entity.Property(item => item.CreditName).HasMaxLength(160);
            entity.HasIndex(item => new { item.MovieProjectId, item.UserId, item.Role }).IsUnique();
            entity.HasIndex(item => new { item.MovieProjectId, item.SortOrder });
            entity.HasOne(item => item.MovieProject).WithMany(item => item.Credits).HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.User).WithMany().HasForeignKey(item => item.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieSoundLibraryReference>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Label).HasMaxLength(160).IsRequired();
            entity.HasIndex(item => new { item.MovieProjectId, item.AssetId }).IsUnique();
            entity.HasIndex(item => new { item.MovieProjectId, item.UpdatedAt });
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MovieSoundTrack>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Kind).HasMaxLength(32).IsRequired();
            entity.Property(item => item.Layer).HasMaxLength(80).IsRequired();
            entity.Property(item => item.Name).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Description).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.SourceKind).HasMaxLength(30).IsRequired();
            entity.Property(item => item.GainDb).HasPrecision(8, 2).IsRequired();
            entity.Property(item => item.ProvenanceJson).HasMaxLength(20_000);
            entity.HasIndex(item => new { item.MovieProjectId, item.MovieSceneId, item.StartMilliseconds });
            entity.HasIndex(item => new { item.MovieProjectId, item.MovieShotId, item.StartMilliseconds });
            entity.HasIndex(item => new { item.MovieProjectId, item.Status });
            entity.HasIndex(item => item.AssetId);
            entity.HasIndex(item => item.GenerationJobId);
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieScene).WithMany().HasForeignKey(item => item.MovieSceneId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieShot).WithMany().HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.ApprovedByUser).WithMany().HasForeignKey(item => item.ApprovedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.Asset).WithMany().HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.GenerationJob).WithMany().HasForeignKey(item => item.GenerationJobId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(item => item.LibraryReference).WithMany(item => item.Tracks).HasForeignKey(item => item.LibraryReferenceId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<MovieSoundApproval>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Decision).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Comment).HasMaxLength(2_000);
            entity.HasIndex(item => new { item.MovieSoundTrackId, item.CreatedAt });
            entity.HasOne(item => item.Track).WithMany(item => item.Approvals).HasForeignKey(item => item.MovieSoundTrackId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.ReviewerUser).WithMany().HasForeignKey(item => item.ReviewerUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<DirectorProjectContext>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.TargetType).HasMaxLength(40).IsRequired();
            entity.Property(item => item.SnapshotJson).HasMaxLength(100_000).IsRequired();
            entity.Property(item => item.SnapshotHash).HasMaxLength(64).IsRequired();
            entity.HasIndex(item => new { item.WorkspaceId, item.UpdatedAt });
            entity.HasIndex(item => new { item.MovieProjectId, item.TargetType, item.TargetId }).IsUnique();
            entity.HasOne(item => item.Workspace).WithMany().HasForeignKey(item => item.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<DirectorProposal>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ContextSnapshotHash).HasMaxLength(64).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Title).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Summary).HasMaxLength(4_000).IsRequired();
            entity.Property(item => item.RationaleJson).HasMaxLength(20_000).IsRequired();
            entity.HasIndex(item => new { item.MovieProjectId, item.CreatedAt });
            entity.HasIndex(item => new { item.WorkspaceId, item.Status, item.CreatedAt });
            entity.HasOne(item => item.Workspace).WithMany().HasForeignKey(item => item.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Context).WithMany(item => item.Proposals).HasForeignKey(item => item.DirectorProjectContextId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.CreatedByUser).WithMany().HasForeignKey(item => item.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<DirectorAction>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ActionType).HasMaxLength(80).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.PayloadJson).HasMaxLength(20_000).IsRequired();
            entity.Property(item => item.IdempotencyKey).HasMaxLength(180);
            entity.Property(item => item.FailureCode).HasMaxLength(100);
            entity.HasIndex(item => new { item.DirectorProposalId, item.CreatedAt });
            entity.HasIndex(item => new { item.WorkspaceId, item.Status, item.CreatedAt });
            entity.HasOne(item => item.Workspace).WithMany().HasForeignKey(item => item.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.MovieProject).WithMany().HasForeignKey(item => item.MovieProjectId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Proposal).WithMany(item => item.Actions).HasForeignKey(item => item.DirectorProposalId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<DirectorActionResult>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.ResultJson).HasMaxLength(20_000);
            entity.Property(item => item.SafeMessage).HasMaxLength(1_000).IsRequired();
            entity.HasIndex(item => new { item.DirectorActionId, item.CreatedAt });
            entity.HasOne(item => item.Action).WithMany(item => item.Results).HasForeignKey(item => item.DirectorActionId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<DirectorDecision>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.DecisionType).HasMaxLength(80).IsRequired();
            entity.Property(item => item.QualityLevel).HasMaxLength(20).IsRequired();
            entity.Property(item => item.RationaleJson).HasMaxLength(20_000).IsRequired();
            entity.Property(item => item.EstimatedCostUsd).HasPrecision(18, 8);
            entity.HasIndex(item => new { item.DirectorProjectContextId, item.CreatedAt });
            entity.HasOne(item => item.Context).WithMany(item => item.Decisions).HasForeignKey(item => item.DirectorProjectContextId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.MovieShot).WithMany().HasForeignKey(item => item.MovieShotId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<DirectorHistoryEvent>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.EventType).HasMaxLength(80).IsRequired();
            entity.Property(item => item.SafeDetailsJson).HasMaxLength(8_000);
            entity.HasIndex(item => new { item.WorkspaceId, item.CreatedAt });
            entity.HasIndex(item => item.DirectorProposalId);
            entity.HasIndex(item => item.DirectorActionId);
            entity.HasOne(item => item.Workspace).WithMany().HasForeignKey(item => item.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.Proposal).WithMany().HasForeignKey(item => item.DirectorProposalId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Action).WithMany(item => item.History).HasForeignKey(item => item.DirectorActionId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<StoredFile>(entity =>
        {
            entity.HasKey(file => file.Id);
            entity.Property(file => file.OriginalFileName).HasMaxLength(255).IsRequired();
            entity.Property(file => file.StoredFileName).HasMaxLength(255).IsRequired();
            entity.Property(file => file.ContentType).HasMaxLength(160).IsRequired();
            entity.Property(file => file.Extension).HasMaxLength(20).IsRequired();
            entity.Property(file => file.StorageProvider).HasMaxLength(40).IsRequired();
            entity.Property(file => file.StorageKey).HasMaxLength(600).IsRequired();
            entity.Property(file => file.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(file => file.TextExtractionStatus).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(file => file.ExtractedText).HasMaxLength(1_000_000);
            entity.Property(file => file.MetadataJson).HasMaxLength(20_000);
            entity.Property(file => file.ContentHashSha256).HasMaxLength(64);
            entity.Property(file => file.ContainerFormat).HasMaxLength(40);
            entity.Property(file => file.DurationSeconds);
            entity.Property(file => file.CreatedAt).IsRequired();
            entity.HasIndex(file => new { file.WorkspaceId, file.CreatedAt });
            entity.HasIndex(file => new { file.UserId, file.CreatedAt });
            entity.HasIndex(file => file.ProjectId);
            entity.HasIndex(file => file.ConversationId);
            entity.HasIndex(file => file.Status);
            entity.HasIndex(file => file.StorageKey).IsUnique();
            entity.HasIndex(file => new { file.WorkspaceId, file.ContentHashSha256 }).IsUnique().HasFilter("\"ContentHashSha256\" IS NOT NULL");
            entity.HasOne(file => file.Workspace).WithMany(workspace => workspace.Files).HasForeignKey(file => file.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(file => file.User).WithMany().HasForeignKey(file => file.UserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(file => file.Project).WithMany(project => project.Files).HasForeignKey(file => file.ProjectId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(file => file.Conversation).WithMany(conversation => conversation.Files).HasForeignKey(file => file.ConversationId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<GenerationJob>(entity =>
        {
            entity.HasKey(job => job.Id);
            entity.Property(job => job.JobType).HasMaxLength(100).IsRequired();
            entity.Property(job => job.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(job => job.Title).HasMaxLength(160);
            entity.Property(job => job.Provider).HasMaxLength(80);
            entity.Property(job => job.ProviderModel).HasMaxLength(160);
            entity.Property(job => job.EstimatedProviderCostUsd).HasPrecision(18, 8);
            entity.Property(job => job.CostEstimateJson).HasMaxLength(8_000);
            entity.Property(job => job.InputJson).HasMaxLength(100_000).IsRequired();
            entity.Property(job => job.IdempotencyKey).HasMaxLength(80);
            entity.Property(job => job.RequestFingerprint).HasMaxLength(64);
            entity.Property(job => job.RequestId).HasMaxLength(128);
            entity.Property(job => job.ResultJson).HasMaxLength(100_000);
            entity.Property(job => job.ErrorCode).HasMaxLength(100);
            entity.Property(job => job.ErrorMessage).HasMaxLength(1_000);
            entity.Property(job => job.ProgressPercent).IsRequired();
            entity.Property(job => job.CancellationRequested).IsRequired();
            entity.Property(job => job.RetryCount).IsRequired();
            entity.Property(job => job.ConcurrencyToken).IsConcurrencyToken().IsRequired();
            entity.Property(job => job.CreatedAt).IsRequired();
            entity.ToTable("GenerationJobs", table => table.HasCheckConstraint("CK_GenerationJobs_ProgressPercent", "\"ProgressPercent\" BETWEEN 0 AND 100"));
            entity.HasIndex(job => new { job.Status, job.QueuedAt, job.CreatedAt });
            entity.HasIndex(job => new { job.WorkspaceId, job.CreatedAt });
            entity.HasIndex(job => new { job.WorkspaceId, job.Status, job.CreatedAt });
            entity.HasIndex(job => job.ProjectId);
            entity.HasIndex(job => job.RetryOfJobId);
            entity.HasIndex(job => new { job.CreatedByUserId, job.IdempotencyKey }).IsUnique().HasFilter("\"IdempotencyKey\" IS NOT NULL");
            entity.HasIndex(job => new { job.WorkspaceId, job.CreatedByUserId, job.JobType })
                .IsUnique()
                .HasDatabaseName("IX_GenerationJobs_ImageActiveByUser")
                .HasFilter("\"JobType\" = 'image.generate' AND \"RequestId\" LIKE 'image-studio:%' AND \"Status\" IN ('Pending', 'Queued', 'Running')");
            entity.HasOne(job => job.Workspace).WithMany().HasForeignKey(job => job.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(job => job.RetryOfJob).WithMany(job => job.Retries).HasForeignKey(job => job.RetryOfJobId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(job => job.Project).WithMany().HasForeignKey(job => job.ProjectId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(job => job.CreatedByUser).WithMany().HasForeignKey(job => job.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<UpscalingJob>(entity =>
        {
            entity.HasKey(job => job.Id);
            entity.Property(job => job.TargetResolution).HasMaxLength(20).IsRequired();
            entity.Property(job => job.Status).HasConversion<string>().HasMaxLength(40).IsRequired();
            entity.Property(job => job.Title).HasMaxLength(160);
            entity.Property(job => job.IdempotencyKey).HasMaxLength(80);
            entity.Property(job => job.RequestFingerprint).HasMaxLength(64).IsRequired();
            entity.Property(job => job.SourceProvenanceJson).HasMaxLength(20_000).IsRequired();
            entity.Property(job => job.OutputProvenanceJson).HasMaxLength(20_000);
            entity.Property(job => job.LastErrorCode).HasMaxLength(100);
            entity.Property(job => job.LastErrorMessage).HasMaxLength(1_000);
            entity.Property(job => job.ProgressPercent).IsRequired();
            entity.Property(job => job.RetryCount).IsRequired();
            entity.Property(job => job.MaxRetryCount).IsRequired();
            entity.ToTable("UpscalingJobs", table => table.HasCheckConstraint("CK_UpscalingJobs_ProgressPercent", "\"ProgressPercent\" BETWEEN 0 AND 100"));
            entity.HasIndex(job => new { job.WorkspaceId, job.CreatedAt });
            entity.HasIndex(job => new { job.WorkspaceId, job.Status, job.CreatedAt });
            entity.HasIndex(job => new { job.WorkspaceId, job.TargetResolution, job.CreatedAt });
            entity.HasIndex(job => new { job.CreatedByUserId, job.IdempotencyKey }).IsUnique().HasFilter("\"IdempotencyKey\" IS NOT NULL");
            entity.HasIndex(job => job.SourceAssetId);
            entity.HasIndex(job => job.OutputAssetId);
            entity.HasOne(job => job.Workspace).WithMany().HasForeignKey(job => job.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(job => job.Project).WithMany().HasForeignKey(job => job.ProjectId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(job => job.CreatedByUser).WithMany().HasForeignKey(job => job.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(job => job.SourceAsset).WithMany().HasForeignKey(job => job.SourceAssetId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(job => job.OutputAsset).WithMany().HasForeignKey(job => job.OutputAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(job => job.CurrentAttempt).WithMany().HasForeignKey(job => job.CurrentAttemptId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<UpscalingAttempt>(entity =>
        {
            entity.HasKey(attempt => attempt.Id);
            entity.Property(attempt => attempt.AttemptNumber).IsRequired();
            entity.Property(attempt => attempt.IdempotencyKey).HasMaxLength(180).IsRequired();
            entity.Property(attempt => attempt.Status).HasConversion<string>().HasMaxLength(40).IsRequired();
            entity.Property(attempt => attempt.ExecutionReference).HasMaxLength(240);
            entity.Property(attempt => attempt.FailureCode).HasMaxLength(100);
            entity.Property(attempt => attempt.SafeMetadataJson).HasMaxLength(8_000);
            entity.HasIndex(attempt => new { attempt.UpscalingJobId, attempt.AttemptNumber }).IsUnique();
            entity.HasIndex(attempt => new { attempt.UpscalingJobId, attempt.IdempotencyKey });
            entity.HasOne(attempt => attempt.UpscalingJob).WithMany(job => job.Attempts).HasForeignKey(attempt => attempt.UpscalingJobId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<UpscalingQualityHandoff>(entity =>
        {
            entity.HasKey(handoff => handoff.Id);
            entity.Property(handoff => handoff.TargetResolution).HasMaxLength(20).IsRequired();
            entity.Property(handoff => handoff.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(handoff => handoff.ReviewNote).HasMaxLength(2_000);
            entity.HasIndex(handoff => new { handoff.UpscalingJobId, handoff.CreatedAt });
            entity.HasIndex(handoff => new { handoff.OutputAssetId, handoff.Status });
            entity.HasOne(handoff => handoff.UpscalingJob).WithMany(job => job.QualityHandoffs).HasForeignKey(handoff => handoff.UpscalingJobId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(handoff => handoff.SourceAsset).WithMany().HasForeignKey(handoff => handoff.SourceAssetId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(handoff => handoff.OutputAsset).WithMany().HasForeignKey(handoff => handoff.OutputAssetId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(handoff => handoff.ReviewedByUser).WithMany().HasForeignKey(handoff => handoff.ReviewedByUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<GenerationProviderAttempt>(entity =>
        {
            entity.HasKey(attempt => attempt.Id);
            entity.Property(attempt => attempt.JobConcurrencyToken).IsRequired();
            entity.Property(attempt => attempt.IdempotencyKey).HasMaxLength(180).IsRequired();
            entity.Property(attempt => attempt.Capability).HasMaxLength(120);
            entity.Property(attempt => attempt.Provider).HasMaxLength(80).IsRequired();
            entity.Property(attempt => attempt.Model).HasMaxLength(160);
            entity.Property(attempt => attempt.ProviderExecutionId).HasMaxLength(240);
            entity.Property(attempt => attempt.ProviderAccountKey).HasMaxLength(180);
            entity.Property(attempt => attempt.ResultClassification).HasMaxLength(40).IsRequired();
            entity.Property(attempt => attempt.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(attempt => attempt.EstimatedProviderCostUsd).HasPrecision(18, 8);
            entity.Property(attempt => attempt.ActualProviderCostUsd).HasPrecision(18, 8);
            entity.Property(attempt => attempt.ProviderSpendReceiptId).HasMaxLength(240);
            entity.Property(attempt => attempt.ProviderSpendReceiptDigest).HasMaxLength(64);
            entity.Property(attempt => attempt.ProviderSpendReceiptKind).HasMaxLength(32);
            entity.Property(attempt => attempt.ProviderSpendReceiptCurrency).HasMaxLength(3);
            entity.Property(attempt => attempt.ProviderSpendReceiptSource).HasMaxLength(40);
            entity.Property(attempt => attempt.ProviderSpendReceiptLastCheckedAt).HasDefaultValue(DateTime.UnixEpoch).IsRequired();
            entity.Property(attempt => attempt.CostEstimateJson).HasMaxLength(8_000);
            entity.Property(attempt => attempt.FailureCode).HasMaxLength(100);
            entity.Property(attempt => attempt.PricingVersion).HasMaxLength(100);
            entity.Property(attempt => attempt.PricingSnapshotJson).HasMaxLength(8_000);
            entity.Property(attempt => attempt.Currency).HasMaxLength(3).IsRequired();
            entity.Property(attempt => attempt.SafeMetadataJson).HasMaxLength(8_000);
            entity.Property(attempt => attempt.FinalizationKey).HasMaxLength(160).IsRequired();
            entity.Property(attempt => attempt.StartedAt).IsRequired();
            entity.HasIndex(attempt => new { attempt.GenerationJobId, attempt.AttemptNumber }).IsUnique();
            entity.HasIndex(attempt => new { attempt.GenerationJobId, attempt.IdempotencyKey });
            entity.HasIndex(attempt => new { attempt.Status, attempt.ProviderSpendReceiptLastCheckedAt, attempt.StartedAt });
            entity.HasIndex(attempt => new { attempt.Provider, attempt.Capability, attempt.StartedAt });
            entity.HasIndex(attempt => attempt.FinalizationKey).IsUnique();
            entity.HasIndex(attempt => new { attempt.Provider, attempt.ProviderAccountKey, attempt.ProviderSpendReceiptId })
                .IsUnique()
                .HasFilter("\"ProviderAccountKey\" IS NOT NULL AND \"ProviderSpendReceiptId\" IS NOT NULL");
            entity.HasOne(attempt => attempt.GenerationJob)
                .WithMany(job => job.ProviderAttempts)
                .HasForeignKey(attempt => attempt.GenerationJobId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ProviderBenchmarkRun>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.RunKey).HasMaxLength(180).IsRequired();
            entity.Property(item => item.BenchmarkDefinition).HasMaxLength(160).IsRequired();
            entity.Property(item => item.FixtureManifestHash).HasMaxLength(128);
            entity.Property(item => item.HarnessVersion).HasMaxLength(80);
            entity.Property(item => item.EnvironmentFingerprint).HasMaxLength(240);
            entity.Property(item => item.ProvenanceJson).HasMaxLength(20_000);
            entity.Property(item => item.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(item => item.CompletionCode).HasMaxLength(100);
            entity.Property(item => item.CreatedAt).IsRequired();
            entity.Property(item => item.StartedAt).IsRequired();
            entity.HasIndex(item => item.RunKey).IsUnique();
            entity.HasIndex(item => new { item.Status, item.CreatedAt });
        });

        builder.Entity<ProviderBenchmarkScenario>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ScenarioKey).HasMaxLength(160).IsRequired();
            entity.Property(item => item.FixtureRevision).HasMaxLength(80).IsRequired();
            entity.Property(item => item.CharacteristicsHash).HasMaxLength(128).IsRequired();
            entity.Property(item => item.ShotType).HasMaxLength(80).IsRequired();
            entity.Property(item => item.CameraMotion).HasMaxLength(120);
            entity.Property(item => item.AspectRatio).HasMaxLength(30);
            entity.Property(item => item.TargetResolution).HasMaxLength(40);
            entity.Property(item => item.CharacteristicsJson).HasMaxLength(40_000);
            entity.Property(item => item.FixtureProvenanceJson).HasMaxLength(20_000);
            entity.Property(item => item.CreatedAt).IsRequired();
            entity.Property(item => item.UpdatedAt).IsRequired();
            entity.HasIndex(item => new { item.ProviderBenchmarkRunId, item.ScenarioKey }).IsUnique();
            entity.HasIndex(item => new { item.CharacteristicsHash, item.ShotType });
            entity.HasOne(item => item.Run)
                .WithMany(item => item.Scenarios)
                .HasForeignKey(item => item.ProviderBenchmarkRunId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ProviderBenchmarkMeasurement>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.MeasurementKey).HasMaxLength(180).IsRequired();
            entity.Property(item => item.ProviderKey).HasMaxLength(80).IsRequired();
            entity.Property(item => item.ModelKey).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(item => item.ErrorCode).HasMaxLength(100);
            entity.Property(item => item.EstimatedCostUsd).HasPrecision(18, 8);
            entity.Property(item => item.ActualCostUsd).HasPrecision(18, 8);
            entity.Property(item => item.QualityScore).HasPrecision(5, 2);
            entity.Property(item => item.ContinuityScore).HasPrecision(5, 2);
            entity.Property(item => item.TemporalStabilityScore).HasPrecision(5, 2);
            entity.Property(item => item.PromptAdherenceScore).HasPrecision(5, 2);
            entity.Property(item => item.Currency).HasMaxLength(3).IsRequired();
            entity.Property(item => item.MetricsJson).HasMaxLength(40_000);
            entity.Property(item => item.ProvenanceJson).HasMaxLength(20_000);
            entity.Property(item => item.StartedAt).IsRequired();
            entity.Property(item => item.RecordedAt).IsRequired();
            entity.HasIndex(item => new { item.ProviderBenchmarkRunId, item.MeasurementKey }).IsUnique();
            entity.HasIndex(item => new { item.ProviderBenchmarkScenarioId, item.ProviderKey, item.ModelKey });
            entity.HasIndex(item => new { item.ProviderKey, item.ModelKey, item.RecordedAt });
            entity.HasOne(item => item.Run)
                .WithMany()
                .HasForeignKey(item => item.ProviderBenchmarkRunId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Scenario)
                .WithMany(item => item.Measurements)
                .HasForeignKey(item => item.ProviderBenchmarkScenarioId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ProviderBenchmarkEvidence>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.EvidenceKey).HasMaxLength(180).IsRequired();
            entity.Property(item => item.EvidenceType).HasMaxLength(60).IsRequired();
            entity.Property(item => item.Source).HasMaxLength(160).IsRequired();
            entity.Property(item => item.Reference).HasMaxLength(600);
            entity.Property(item => item.ContentHash).HasMaxLength(128);
            entity.Property(item => item.PayloadJson).HasMaxLength(40_000);
            entity.Property(item => item.ProvenanceJson).HasMaxLength(20_000);
            entity.Property(item => item.CapturedAt).IsRequired();
            entity.Property(item => item.CreatedAt).IsRequired();
            entity.HasIndex(item => new { item.ProviderBenchmarkMeasurementId, item.EvidenceKey }).IsUnique();
            entity.HasIndex(item => new { item.EvidenceType, item.CapturedAt });
            entity.HasOne(item => item.Measurement)
                .WithMany(item => item.Evidence)
                .HasForeignKey(item => item.ProviderBenchmarkMeasurementId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ProviderCapabilityPricing>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.CapabilityKey).HasMaxLength(80).IsRequired();
            entity.Property(item => item.ProviderKey).HasMaxLength(80).IsRequired();
            entity.Property(item => item.ModelKey).HasMaxLength(160).IsRequired();
            entity.Property(item => item.SourceResolution).HasMaxLength(20).IsRequired();
            entity.Property(item => item.TargetResolution).HasMaxLength(20).IsRequired();
            entity.Property(item => item.QualityTier).HasMaxLength(30).IsRequired();
            entity.Property(item => item.ProcessingPath).HasMaxLength(60).IsRequired();
            entity.Property(item => item.BasePriceUsdPerSecondMin).HasPrecision(18, 8);
            entity.Property(item => item.BasePriceUsdPerSecondMax).HasPrecision(18, 8);
            entity.Property(item => item.BasePriceUsdFixedMin).HasPrecision(18, 8);
            entity.Property(item => item.BasePriceUsdFixedMax).HasPrecision(18, 8);
            entity.Property(item => item.UpscalePriceUsdPerSecondMin).HasPrecision(18, 8);
            entity.Property(item => item.UpscalePriceUsdPerSecondMax).HasPrecision(18, 8);
            entity.Property(item => item.UpscalePriceUsdFixedMin).HasPrecision(18, 8);
            entity.Property(item => item.UpscalePriceUsdFixedMax).HasPrecision(18, 8);
            entity.Property(item => item.Currency).HasMaxLength(3).IsRequired();
            entity.Property(item => item.PricingVersion).HasMaxLength(100).IsRequired();
            entity.Property(item => item.Source).HasMaxLength(500).IsRequired();
            entity.HasIndex(item => new { item.CapabilityKey, item.IsActive, item.ProviderKey, item.ModelKey });
            entity.HasIndex(item => new { item.SourceResolution, item.TargetResolution, item.QualityTier, item.ProcessingPath });
        });

        builder.Entity<GenerationJobOutput>(entity =>
        {
            entity.HasKey(output => output.Id);
            entity.Property(output => output.OutputType).HasMaxLength(80).IsRequired();
            entity.Property(output => output.MetadataJson).HasMaxLength(20_000);
            entity.Property(output => output.CreatedAt).IsRequired();
            entity.HasIndex(output => output.GenerationJobId);
            entity.HasIndex(output => output.StoredFileId);
            entity.HasOne(output => output.GenerationJob).WithMany(job => job.Outputs).HasForeignKey(output => output.GenerationJobId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(output => output.StoredFile).WithMany(file => file.GenerationJobOutputs).HasForeignKey(output => output.StoredFileId).OnDelete(DeleteBehavior.Restrict);
        });


        builder.Entity<ProviderCircuit>(entity =>
        {
            entity.HasKey(circuit => circuit.Id);
            entity.Property(circuit => circuit.ProviderKey).HasMaxLength(80).IsRequired();
            entity.Property(circuit => circuit.Capability).HasMaxLength(120).IsRequired();
            entity.Property(circuit => circuit.State).HasMaxLength(20).IsRequired();
            entity.Property(circuit => circuit.RowVersion).IsConcurrencyToken().IsRequired();
            entity.Property(circuit => circuit.UpdatedAt).IsRequired();
            entity.HasIndex(circuit => new { circuit.ProviderKey, circuit.Capability }).IsUnique();
            entity.HasIndex(circuit => new { circuit.State, circuit.OpenUntil });
        });

        builder.Entity<ProviderExecutionFinalization>(entity =>
        {
            entity.HasKey(finalization => finalization.Id);
            entity.Property(finalization => finalization.IdempotencyKey).HasMaxLength(180).IsRequired();
            entity.Property(finalization => finalization.State).HasMaxLength(20).IsRequired();
            entity.Property(finalization => finalization.ResultCategory).HasMaxLength(40);
            entity.Property(finalization => finalization.ResultCode).HasMaxLength(100);
            entity.Property(finalization => finalization.ClaimedAt).IsRequired();
            entity.HasIndex(finalization => new { finalization.GenerationJobId, finalization.IdempotencyKey }).IsUnique();
            entity.HasIndex(finalization => new { finalization.State, finalization.ClaimExpiresAt });
            entity.HasOne(finalization => finalization.GenerationJob).WithMany().HasForeignKey(finalization => finalization.GenerationJobId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ActivityReadState>(entity =>
        {
            entity.HasKey(read => read.Id);
            entity.Property(read => read.ReadAt).IsRequired();
            entity.HasIndex(read => new { read.UserId, read.GenerationJobId }).IsUnique();
            entity.HasIndex(read => read.GenerationJobId);
            entity.HasOne(read => read.User).WithMany().HasForeignKey(read => read.UserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(read => read.GenerationJob).WithMany().HasForeignKey(read => read.GenerationJobId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Notification>(entity =>
        {
            entity.HasKey(notification => notification.Id);
            entity.Property(notification => notification.Type).HasMaxLength(60).IsRequired();
            entity.Property(notification => notification.DeduplicationKey).HasMaxLength(180).IsRequired();
            entity.Property(notification => notification.ResourceTitle).HasMaxLength(160);
            entity.Property(notification => notification.CreatedAt).IsRequired();
            entity.HasIndex(notification => new { notification.UserId, notification.WorkspaceId, notification.ReadAt, notification.CreatedAt });
            entity.HasIndex(notification => new { notification.UserId, notification.DeduplicationKey }).IsUnique();
            entity.HasIndex(notification => notification.GenerationJobId);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(notification => notification.UserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Workspace>().WithMany().HasForeignKey(notification => notification.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Project>().WithMany().HasForeignKey(notification => notification.ProjectId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<GenerationJob>().WithMany().HasForeignKey(notification => notification.GenerationJobId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<Asset>().WithMany().HasForeignKey(notification => notification.AssetId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<Asset>(entity =>
        {
            entity.HasKey(asset => asset.Id);
            entity.Property(asset => asset.Name).HasMaxLength(255).IsRequired();
            entity.Property(asset => asset.Description).HasMaxLength(2_000);
            entity.Property(asset => asset.AssetType).HasMaxLength(40).IsRequired();
            entity.Property(asset => asset.MimeType).HasMaxLength(160);
            entity.Property(asset => asset.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(asset => asset.MetadataJson).HasMaxLength(20_000);
            entity.Property(asset => asset.CreatedAt).IsRequired();
            entity.Property(asset => asset.UpdatedAt).IsRequired();
            entity.HasIndex(asset => new { asset.WorkspaceId, asset.Status, asset.CreatedAt });
            entity.HasIndex(asset => new { asset.WorkspaceId, asset.AssetType, asset.Status, asset.CreatedAt });
            entity.HasIndex(asset => new { asset.ProjectId, asset.Status, asset.CreatedAt });
            entity.HasIndex(asset => new { asset.WorkspaceId, asset.Name });
            entity.HasIndex(asset => asset.StoredFileId);
            entity.HasIndex(asset => asset.SourceGenerationJobId);
            entity.HasOne(asset => asset.Workspace).WithMany(workspace => workspace.Assets).HasForeignKey(asset => asset.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(asset => asset.Project).WithMany(project => project.Assets).HasForeignKey(asset => asset.ProjectId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(asset => asset.CreatedByUser).WithMany().HasForeignKey(asset => asset.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(asset => asset.StoredFile).WithMany(file => file.Assets).HasForeignKey(asset => asset.StoredFileId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(asset => asset.SourceGenerationJob).WithMany(job => job.Assets).HasForeignKey(asset => asset.SourceGenerationJobId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AssetRepresentation>(entity =>
        {
            entity.HasKey(representation => representation.Id);
            entity.Property(representation => representation.RepresentationType).HasMaxLength(30).IsRequired();
            entity.Property(representation => representation.FileName).HasMaxLength(255).IsRequired();
            entity.Property(representation => representation.ContentType).HasMaxLength(160).IsRequired();
            entity.Property(representation => representation.SizeBytes).IsRequired();
            entity.Property(representation => representation.CreatedAt).IsRequired();
            entity.HasIndex(representation => new { representation.AssetId, representation.RepresentationType }).IsUnique();
            entity.HasIndex(representation => representation.StoredFileId).IsUnique();
            entity.HasOne(representation => representation.Asset).WithMany(asset => asset.Representations).HasForeignKey(representation => representation.AssetId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(representation => representation.StoredFile).WithMany(file => file.AssetRepresentations).HasForeignKey(representation => representation.StoredFileId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<GeneratedMediaProvenance>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.OutputType).HasMaxLength(80).IsRequired();
            entity.Property(item => item.IngestionKey).HasMaxLength(240).IsRequired();
            entity.Property(item => item.ContentHashSha256).HasMaxLength(64).IsRequired();
            entity.Property(item => item.ParentContentHashSha256).HasMaxLength(64);
            entity.Property(item => item.ChainHashSha256).HasMaxLength(64).IsRequired();
            entity.Property(item => item.SafeMetadataJson).HasMaxLength(20_000);
            entity.Property(item => item.CleanupReason).HasMaxLength(120);
            entity.HasIndex(item => item.IngestionKey).IsUnique();
            entity.HasIndex(item => new { item.WorkspaceId, item.CreatedAt });
            entity.HasIndex(item => item.GenerationJobId);
            entity.HasIndex(item => item.MovieTakeId);
            entity.HasIndex(item => item.MovieClipId);
            entity.HasOne(item => item.Workspace).WithMany().HasForeignKey(item => item.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.StoredFile).WithMany(file => file.GeneratedMediaProvenance).HasForeignKey(item => item.StoredFileId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.GenerationJob).WithMany(job => job.GeneratedMediaProvenance).HasForeignKey(item => item.GenerationJobId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(item => item.Asset).WithMany(asset => asset.GeneratedMediaProvenance).HasForeignKey(item => item.AssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<MovieTake>().WithMany().HasForeignKey(item => item.MovieTakeId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<MovieClip>().WithMany().HasForeignKey(item => item.MovieClipId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<ResearchSource>(entity =>
        {
            entity.HasKey(source => source.Id);
            entity.Property(source => source.CitationId).HasMaxLength(16).IsRequired();
            entity.Property(source => source.Url).HasMaxLength(2_000);
            entity.Property(source => source.CanonicalUrl).HasMaxLength(2_000);
            entity.Property(source => source.Title).HasMaxLength(300).IsRequired();
            entity.Property(source => source.Domain).HasMaxLength(160).IsRequired();
            entity.Property(source => source.Publisher).HasMaxLength(300);
            entity.Property(source => source.SourceType).HasMaxLength(40).IsRequired();
            entity.Property(source => source.Snippet).HasMaxLength(2_000);
            entity.Property(source => source.ExtractedText).HasMaxLength(20_000);
            entity.Property(source => source.SearchQuery).HasMaxLength(800);
            entity.Property(source => source.MetadataJson).HasMaxLength(8_000);
            entity.HasIndex(source => new { source.GenerationJobId, source.CitationId }).IsUnique();
            entity.HasIndex(source => new { source.WorkspaceId, source.RetrievedAt });
            entity.HasOne(source => source.Workspace).WithMany().HasForeignKey(source => source.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(source => source.GenerationJob).WithMany(job => job.ResearchSources).HasForeignKey(source => source.GenerationJobId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(source => source.StoredFile).WithMany().HasForeignKey(source => source.StoredFileId).OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<ResearchEvidence>(entity =>
        {
            entity.HasKey(evidence => evidence.Id);
            entity.Property(evidence => evidence.Topic).HasMaxLength(240).IsRequired();
            entity.Property(evidence => evidence.Excerpt).HasMaxLength(4_000).IsRequired();
            entity.Property(evidence => evidence.Context).HasMaxLength(4_000);
            entity.Property(evidence => evidence.CreatedAt).IsRequired();
            entity.HasIndex(evidence => new { evidence.GenerationJobId, evidence.ResearchSourceId });
            entity.HasIndex(evidence => evidence.WorkspaceId);
            entity.HasOne(evidence => evidence.Workspace).WithMany().HasForeignKey(evidence => evidence.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(evidence => evidence.GenerationJob).WithMany().HasForeignKey(evidence => evidence.GenerationJobId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(evidence => evidence.ResearchSource).WithMany(source => source.Evidence).HasForeignKey(evidence => evidence.ResearchSourceId).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<ChatMessageAttachment>(entity =>
        {
            entity.HasKey(attachment => new { attachment.ChatMessageId, attachment.StoredFileId });
            entity.Property(attachment => attachment.SortOrder).IsRequired();
            entity.HasIndex(attachment => new { attachment.StoredFileId, attachment.ChatMessageId });
            entity.HasOne(attachment => attachment.ChatMessage)
                .WithMany(message => message.Attachments)
                .HasForeignKey(attachment => attachment.ChatMessageId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(attachment => attachment.StoredFile)
                .WithMany(file => file.Attachments)
                .HasForeignKey(attachment => attachment.StoredFileId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Conversation>(entity =>
        {
            entity.HasKey(conversation => conversation.Id);
            entity.Property(conversation => conversation.Title).HasMaxLength(160).IsRequired();
            entity.Property(conversation => conversation.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(conversation => conversation.CreatedAt).IsRequired();
            entity.Property(conversation => conversation.UpdatedAt).IsRequired();
            entity.Property(conversation => conversation.LastMessageAt);
            entity.Property(conversation => conversation.NextMessageSequence).IsRequired();
            entity.HasIndex(conversation => new { conversation.UserId, conversation.WorkspaceId, conversation.Status, conversation.UpdatedAt });
            entity.HasIndex(conversation => new { conversation.WorkspaceId, conversation.UpdatedAt });
            entity.HasOne(conversation => conversation.Workspace)
                .WithMany(workspace => workspace.Conversations)
                .HasForeignKey(conversation => conversation.WorkspaceId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(conversation => conversation.User)
                .WithMany()
                .HasForeignKey(conversation => conversation.UserId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(conversation => conversation.Project)
                .WithMany()
                .HasForeignKey(conversation => conversation.ProjectId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<ChatMessage>(entity =>
        {
            entity.HasKey(message => message.Id);
            entity.Property(message => message.Role).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(message => message.Content).HasMaxLength(20000).IsRequired();
            entity.Property(message => message.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(message => message.Sequence).IsRequired();
            entity.Property(message => message.AttachmentManifestJson).HasMaxLength(10000);
            entity.Property(message => message.RequestId).HasMaxLength(80);
            entity.Property(message => message.ProviderKey).HasMaxLength(80);
            entity.Property(message => message.ModelKey).HasMaxLength(160);
            entity.Property(message => message.FinishReason).HasMaxLength(80);
            entity.HasIndex(message => new { message.ConversationId, message.Sequence }).IsUnique();
            entity.HasIndex(message => new { message.ConversationId, message.CreatedAt, message.Id });
            entity.HasIndex(message => new { message.ConversationId, message.RequestId }).IsUnique().HasFilter("\"RequestId\" IS NOT NULL");
            entity.HasOne(message => message.Conversation)
                .WithMany(conversation => conversation.Messages)
                .HasForeignKey(message => message.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<UsageTransaction>(entity =>
        {
            entity.HasKey(transaction => transaction.Id);
            entity.Property(transaction => transaction.RequestId).HasMaxLength(80).IsRequired();
            entity.Property(transaction => transaction.Feature).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(transaction => transaction.Provider).HasMaxLength(80).IsRequired();
            entity.Property(transaction => transaction.Model).HasMaxLength(160).IsRequired();
            entity.Property(transaction => transaction.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(transaction => transaction.ChargedUnit).HasConversion<string>().HasMaxLength(20).IsRequired();
            entity.Property(transaction => transaction.Currency).HasMaxLength(3).IsRequired();
            entity.Property(transaction => transaction.CostBasis).HasMaxLength(20);
            entity.Property(transaction => transaction.ProviderCostUsd).HasPrecision(18, 8).IsRequired();
            entity.Property(transaction => transaction.ChargedAmount).HasPrecision(18, 8).IsRequired();
            entity.Property(transaction => transaction.ReversedAmount).HasPrecision(18, 8).IsRequired();
            entity.Property(transaction => transaction.EstimatedProviderCostUsd).HasPrecision(18, 8);
            entity.Property(transaction => transaction.ProviderCostKnown).IsRequired();
            entity.Property(transaction => transaction.IsBillable).IsRequired();
            entity.Property(transaction => transaction.PricingVersion).HasMaxLength(100);
            entity.Property(transaction => transaction.PricingSnapshotJson).HasMaxLength(8_000);
            entity.Property(transaction => transaction.CostEstimateJson).HasMaxLength(8_000);
            entity.Property(transaction => transaction.SafeMetadataJson).HasMaxLength(8_000);
            entity.Property(transaction => transaction.FailureCode).HasMaxLength(80);
            entity.Property(transaction => transaction.AnomalyCode).HasMaxLength(100);
            entity.Property(transaction => transaction.CreatedAt).IsRequired();
            entity.HasIndex(transaction => new { transaction.WorkspaceId, transaction.CreatedAt });
            entity.HasIndex(transaction => new { transaction.UserId, transaction.CreatedAt });
            entity.HasIndex(transaction => new { transaction.GenerationJobId, transaction.CreatedAt });
            entity.HasIndex(transaction => transaction.Feature);
            entity.HasIndex(transaction => transaction.Status);
            entity.HasIndex(transaction => transaction.Provider);
            entity.HasIndex(transaction => transaction.IsAnomalous);
            entity.HasIndex(transaction => new { transaction.WorkspaceId, transaction.RequestId, transaction.Feature }).IsUnique();
            entity.HasOne<Workspace>().WithMany().HasForeignKey(transaction => transaction.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(transaction => transaction.UserId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Project>().WithMany().HasForeignKey(transaction => transaction.ProjectId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<Conversation>().WithMany().HasForeignKey(transaction => transaction.ConversationId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(transaction => transaction.GenerationJob).WithMany().HasForeignKey(transaction => transaction.GenerationJobId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<UsageTransactionAdjustment>(entity =>
        {
            entity.HasKey(adjustment => adjustment.Id);
            entity.Property(adjustment => adjustment.Type).HasConversion<string>().HasMaxLength(20).IsRequired();
            entity.Property(adjustment => adjustment.AmountUsd).HasPrecision(18, 8).IsRequired();
            entity.Property(adjustment => adjustment.Currency).HasMaxLength(3).IsRequired();
            entity.Property(adjustment => adjustment.IdempotencyKey).HasMaxLength(180).IsRequired();
            entity.Property(adjustment => adjustment.Reason).HasMaxLength(500).IsRequired();
            entity.Property(adjustment => adjustment.CreatedAt).IsRequired();
            entity.HasIndex(adjustment => new { adjustment.WorkspaceId, adjustment.IdempotencyKey }).IsUnique();
            // Refunds and reversals always consume the full remaining charge.
            // A unique transaction link prevents concurrent retries with different
            // idempotency keys from creating multiple full adjustments.
            entity.HasIndex(adjustment => adjustment.UsageTransactionId).IsUnique();
            entity.HasOne(adjustment => adjustment.Workspace).WithMany().HasForeignKey(adjustment => adjustment.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(adjustment => adjustment.UsageTransaction).WithMany(transaction => transaction.Adjustments).HasForeignKey(adjustment => adjustment.UsageTransactionId).OnDelete(DeleteBehavior.Restrict);
            entity.ToTable("UsageTransactionAdjustments", table => table.HasCheckConstraint("CK_UsageTransactionAdjustments_PositiveAmount", "\"AmountUsd\" > 0"));
        });
        builder.Entity<Plan>(entity =>
        {
            entity.HasKey(plan => plan.Id);
            entity.Property(plan => plan.Code).HasMaxLength(40).IsRequired();
            entity.Property(plan => plan.Name).HasMaxLength(80).IsRequired();
            entity.Property(plan => plan.Description).HasMaxLength(500);
            entity.Property(plan => plan.MonthlyPriceUsd).HasPrecision(18, 2).IsRequired();
            entity.Property(plan => plan.Currency).HasMaxLength(3).IsRequired();
            entity.Property(plan => plan.MonthlyCreditAllowance).IsRequired();
            entity.Property(plan => plan.CreatedAt).IsRequired();
            entity.Property(plan => plan.UpdatedAt).IsRequired();
            entity.HasIndex(plan => plan.Code).IsUnique();
            entity.HasData(DefaultPlanCatalog.All.Select(plan => new
            {
                plan.Id, plan.Code, plan.Name, plan.Description, plan.MonthlyPriceUsd,
                plan.MonthlyCreditAllowance, plan.Currency, plan.IsActive, plan.SortOrder,
                CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                UpdatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            }));
        });
        builder.Entity<Subscription>(entity =>
        {
            entity.HasKey(subscription => subscription.Id);
            entity.Property(subscription => subscription.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(subscription => subscription.BillingProvider).HasMaxLength(60);
            entity.Property(subscription => subscription.ProviderSubscriptionReference).HasMaxLength(200);
            entity.Property(subscription => subscription.CreatedAt).IsRequired();
            entity.Property(subscription => subscription.UpdatedAt).IsRequired();
            entity.HasIndex(subscription => subscription.WorkspaceId)
                .IsUnique()
                .HasFilter("\"Status\" <> 'Cancelled'");
            entity.HasIndex(subscription => new { subscription.Status, subscription.NextRenewalAt });
            entity.HasOne(subscription => subscription.Workspace).WithMany().HasForeignKey(subscription => subscription.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(subscription => subscription.Plan).WithMany(plan => plan.Subscriptions).HasForeignKey(subscription => subscription.PlanId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ProviderCustomerReference>(entity =>
        {
            entity.HasKey(reference => reference.Id);
            entity.Property(reference => reference.Provider).HasMaxLength(60).IsRequired();
            entity.Property(reference => reference.ProviderCustomerReferenceValue).HasMaxLength(240).IsRequired();
            entity.Property(reference => reference.CreatedAt).IsRequired();
            entity.Property(reference => reference.UpdatedAt).IsRequired();
            entity.HasIndex(reference => new { reference.WorkspaceId, reference.Provider, reference.ProviderCustomerReferenceValue }).IsUnique();
            entity.HasIndex(reference => new { reference.WorkspaceId, reference.Provider, reference.IsDefault });
            entity.HasOne(reference => reference.Workspace).WithMany().HasForeignKey(reference => reference.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<CheckoutSession>(entity =>
        {
            entity.HasKey(session => session.Id);
            entity.Property(session => session.Provider).HasMaxLength(60).IsRequired();
            entity.Property(session => session.ProviderSessionReference).HasMaxLength(240);
            entity.Property(session => session.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(session => session.IdempotencyKey).HasMaxLength(180).IsRequired();
            entity.Property(session => session.Currency).HasMaxLength(3).IsRequired();
            entity.Property(session => session.Amount).HasPrecision(18, 2).IsRequired();
            entity.Property(session => session.FailureReason).HasMaxLength(500);
            entity.Property(session => session.CreatedAt).IsRequired();
            entity.HasIndex(session => new { session.WorkspaceId, session.IdempotencyKey }).IsUnique();
            entity.HasIndex(session => new { session.Provider, session.ProviderSessionReference }).IsUnique().HasFilter("\"ProviderSessionReference\" IS NOT NULL");
            entity.HasIndex(session => new { session.Status, session.ExpiresAt });
            entity.HasOne(session => session.Workspace).WithMany().HasForeignKey(session => session.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(session => session.Plan).WithMany().HasForeignKey(session => session.PlanId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(session => session.Subscription).WithMany().HasForeignKey(session => session.SubscriptionId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<PaymentAttempt>(entity =>
        {
            entity.HasKey(attempt => attempt.Id);
            entity.Property(attempt => attempt.Provider).HasMaxLength(60).IsRequired();
            entity.Property(attempt => attempt.ProviderPaymentReference).HasMaxLength(240);
            entity.Property(attempt => attempt.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(attempt => attempt.Amount).HasPrecision(18, 2).IsRequired();
            entity.Property(attempt => attempt.Currency).HasMaxLength(3).IsRequired();
            entity.Property(attempt => attempt.IdempotencyKey).HasMaxLength(180).IsRequired();
            entity.Property(attempt => attempt.FailureCode).HasMaxLength(100);
            entity.Property(attempt => attempt.FailureReason).HasMaxLength(500);
            entity.Property(attempt => attempt.CreatedAt).IsRequired();
            entity.Property(attempt => attempt.UpdatedAt).IsRequired();
            entity.HasIndex(attempt => new { attempt.WorkspaceId, attempt.IdempotencyKey }).IsUnique();
            entity.HasIndex(attempt => new { attempt.Provider, attempt.ProviderPaymentReference }).IsUnique().HasFilter("\"ProviderPaymentReference\" IS NOT NULL");
            entity.HasIndex(attempt => new { attempt.WorkspaceId, attempt.CreatedAt });
            entity.HasIndex(attempt => attempt.Status);
            entity.HasOne(attempt => attempt.Workspace).WithMany().HasForeignKey(attempt => attempt.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(attempt => attempt.Subscription).WithMany().HasForeignKey(attempt => attempt.SubscriptionId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(attempt => attempt.CheckoutSession).WithMany(session => session.PaymentAttempts).HasForeignKey(attempt => attempt.CheckoutSessionId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(attempt => attempt.CreditLedgerEntry).WithMany().HasForeignKey(attempt => attempt.CreditLedgerEntryId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<PaymentEvent>(entity =>
        {
            entity.HasKey(paymentEvent => paymentEvent.Id);
            entity.Property(paymentEvent => paymentEvent.Provider).HasMaxLength(60).IsRequired();
            entity.Property(paymentEvent => paymentEvent.ProviderEventReference).HasMaxLength(240).IsRequired();
            entity.Property(paymentEvent => paymentEvent.Type).HasConversion<string>().HasMaxLength(40).IsRequired();
            entity.Property(paymentEvent => paymentEvent.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(paymentEvent => paymentEvent.PayloadHash).HasMaxLength(64).IsRequired();
            entity.Property(paymentEvent => paymentEvent.PayloadJson).HasMaxLength(100_000).IsRequired();
            entity.Property(paymentEvent => paymentEvent.Reason).HasMaxLength(500);
            entity.Property(paymentEvent => paymentEvent.FailureReason).HasMaxLength(500);
            entity.Property(paymentEvent => paymentEvent.OccurredAt).IsRequired();
            entity.Property(paymentEvent => paymentEvent.ReceivedAt).IsRequired();
            entity.HasIndex(paymentEvent => new { paymentEvent.Provider, paymentEvent.ProviderEventReference }).IsUnique();
            entity.HasIndex(paymentEvent => new { paymentEvent.Status, paymentEvent.ReceivedAt });
            entity.HasIndex(paymentEvent => paymentEvent.WorkspaceId);
            entity.HasOne(paymentEvent => paymentEvent.Workspace).WithMany().HasForeignKey(paymentEvent => paymentEvent.WorkspaceId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(paymentEvent => paymentEvent.Subscription).WithMany().HasForeignKey(paymentEvent => paymentEvent.SubscriptionId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(paymentEvent => paymentEvent.CheckoutSession).WithMany().HasForeignKey(paymentEvent => paymentEvent.CheckoutSessionId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne(paymentEvent => paymentEvent.PaymentAttempt).WithMany().HasForeignKey(paymentEvent => paymentEvent.PaymentAttemptId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<PaymentRefund>(entity =>
        {
            entity.HasKey(refund => refund.Id);
            entity.Property(refund => refund.Provider).HasMaxLength(60).IsRequired();
            entity.Property(refund => refund.ProviderRefundReference).HasMaxLength(240);
            entity.Property(refund => refund.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(refund => refund.Amount).HasPrecision(18, 2).IsRequired();
            entity.Property(refund => refund.Currency).HasMaxLength(3).IsRequired();
            entity.Property(refund => refund.IdempotencyKey).HasMaxLength(180).IsRequired();
            entity.Property(refund => refund.Reason).HasMaxLength(500).IsRequired();
            entity.Property(refund => refund.FailureReason).HasMaxLength(500);
            entity.Property(refund => refund.CreatedAt).IsRequired();
            entity.Property(refund => refund.UpdatedAt).IsRequired();
            entity.HasIndex(refund => new { refund.WorkspaceId, refund.IdempotencyKey }).IsUnique();
            entity.HasIndex(refund => new { refund.Provider, refund.ProviderRefundReference }).IsUnique().HasFilter("\"ProviderRefundReference\" IS NOT NULL");
            entity.HasIndex(refund => new { refund.PaymentAttemptId, refund.CreatedAt });
            entity.HasOne(refund => refund.Workspace).WithMany().HasForeignKey(refund => refund.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(refund => refund.PaymentAttempt).WithMany(attempt => attempt.Refunds).HasForeignKey(refund => refund.PaymentAttemptId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<SubscriptionLifecycleEvent>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Type).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(item => item.Source).HasMaxLength(60).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(500).IsRequired();
            entity.Property(item => item.ProviderEventReference).HasMaxLength(240);
            entity.Property(item => item.CreatedAt).IsRequired();
            entity.HasIndex(item => new { item.SubscriptionId, item.CreatedAt });
            entity.HasIndex(item => item.ProviderEventReference);
            entity.HasOne(item => item.Workspace).WithMany().HasForeignKey(item => item.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(item => item.Subscription).WithMany().HasForeignKey(item => item.SubscriptionId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<PaymentReconciliationRecord>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Provider).HasMaxLength(60).IsRequired();
            entity.Property(item => item.ProviderObjectType).HasMaxLength(60).IsRequired();
            entity.Property(item => item.ProviderObjectReference).HasMaxLength(240).IsRequired();
            entity.Property(item => item.LocalEntityType).HasMaxLength(60);
            entity.Property(item => item.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(500).IsRequired();
            entity.Property(item => item.CreatedAt).IsRequired();
            entity.Property(item => item.UpdatedAt).IsRequired();
            entity.HasIndex(item => new { item.Provider, item.ProviderObjectType, item.ProviderObjectReference }).IsUnique();
            entity.HasIndex(item => new { item.Status, item.UpdatedAt });
            entity.HasIndex(item => item.WorkspaceId);
            entity.HasOne(item => item.Workspace).WithMany().HasForeignKey(item => item.WorkspaceId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<BillingPeriod>(entity =>
        {
            entity.HasKey(period => period.Id);
            entity.Property(period => period.Status).HasConversion<string>().HasMaxLength(30).IsRequired();
            entity.Property(period => period.IncludedCredits).IsRequired();
            entity.Property(period => period.CreatedAt).IsRequired();
            entity.HasIndex(period => new { period.SubscriptionId, period.StartsAt }).IsUnique();
            entity.HasIndex(period => new { period.Status, period.EndsAt });
            entity.HasOne(period => period.Subscription).WithMany(subscription => subscription.BillingPeriods).HasForeignKey(period => period.SubscriptionId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<CreditEntitlement>(entity =>
        {
            entity.HasKey(entitlement => entitlement.Id);
            entity.Property(entitlement => entitlement.Type).HasConversion<string>().HasMaxLength(40).IsRequired();
            entity.Property(entitlement => entitlement.GrantedCredits).IsRequired();
            entity.Property(entitlement => entitlement.IdempotencyKey).HasMaxLength(180).IsRequired();
            entity.Property(entitlement => entitlement.SourceReference).HasMaxLength(200);
            entity.Property(entitlement => entitlement.CreatedAt).IsRequired();
            entity.HasIndex(entitlement => new { entitlement.WorkspaceId, entitlement.IdempotencyKey }).IsUnique();
            entity.HasIndex(entitlement => new { entitlement.WorkspaceId, entitlement.ExpiresAt });
            entity.HasOne(entitlement => entitlement.Workspace).WithMany().HasForeignKey(entitlement => entitlement.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(entitlement => entitlement.BillingPeriod).WithMany(period => period.CreditEntitlements).HasForeignKey(entitlement => entitlement.BillingPeriodId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<CreditLedgerEntry>(entity =>
        {
            entity.HasKey(entry => entry.Id);
            entity.Property(entry => entry.Type).HasConversion<string>().HasMaxLength(40).IsRequired();
            entity.Property(entry => entry.Amount).IsRequired();
            entity.Property(entry => entry.IdempotencyKey).HasMaxLength(180).IsRequired();
            entity.Property(entry => entry.Reason).HasMaxLength(500).IsRequired();
            entity.Property(entry => entry.CreatedAt).IsRequired();
            entity.HasIndex(entry => new { entry.WorkspaceId, entry.IdempotencyKey }).IsUnique();
            entity.HasIndex(entry => new { entry.WorkspaceId, entry.CreatedAt });
            entity.HasIndex(entry => entry.UsageTransactionId)
                .IsUnique()
                .HasFilter("\"UsageTransactionId\" IS NOT NULL AND \"Type\" = 'Debit'");
            entity.HasIndex(entry => entry.ReversesEntryId)
                .IsUnique()
                .HasFilter("\"ReversesEntryId\" IS NOT NULL");
            entity.HasOne(entry => entry.Workspace).WithMany().HasForeignKey(entry => entry.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(entry => entry.CreditEntitlement).WithMany(entitlement => entitlement.LedgerEntries).HasForeignKey(entry => entry.CreditEntitlementId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(entry => entry.UsageTransaction).WithMany().HasForeignKey(entry => entry.UsageTransactionId).OnDelete(DeleteBehavior.SetNull);
            entity.ToTable("CreditLedgerEntries", table => table.HasCheckConstraint("CK_CreditLedgerEntries_NonZeroAmount", "\"Amount\" <> 0"));
        });
        builder.Entity<CreditLedgerAllocation>(entity =>
        {
            entity.HasKey(allocation => allocation.Id);
            entity.Property(allocation => allocation.Amount).IsRequired();
            entity.HasIndex(allocation => new { allocation.CreditLedgerEntryId, allocation.CreditEntitlementId }).IsUnique();
            entity.HasIndex(allocation => new { allocation.CreditEntitlementId, allocation.CreditLedgerEntryId });
            entity.HasOne(allocation => allocation.CreditLedgerEntry)
                .WithMany(entry => entry.Allocations)
                .HasForeignKey(allocation => allocation.CreditLedgerEntryId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(allocation => allocation.CreditEntitlement)
                .WithMany(entitlement => entitlement.Allocations)
                .HasForeignKey(allocation => allocation.CreditEntitlementId)
                .OnDelete(DeleteBehavior.Restrict);
            entity.ToTable("CreditLedgerAllocations", table => table.HasCheckConstraint("CK_CreditLedgerAllocations_NonZeroAmount", "\"Amount\" <> 0"));
        });
        builder.Entity<AutopilotEvent>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.EventType).HasMaxLength(80).IsRequired();
            entity.Property(item => item.SourceSystem).HasMaxLength(60).IsRequired();
            entity.Property(item => item.ExternalEventId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.IdempotencyKey).HasMaxLength(320).IsRequired();
            entity.Property(item => item.PayloadHash).HasMaxLength(80).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(40).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(400);
            entity.Property(item => item.WaveKey).HasMaxLength(120);
            entity.Property(item => item.TaskId).HasMaxLength(200);
            entity.Property(item => item.Branch).HasMaxLength(300);
            entity.Property(item => item.BaseSha).HasMaxLength(64);
            entity.Property(item => item.CandidateSha).HasMaxLength(64);
            entity.HasIndex(item => new { item.SourceSystem, item.ExternalEventId }).IsUnique();
            entity.HasIndex(item => item.IdempotencyKey).IsUnique();
            entity.HasIndex(item => new { item.Status, item.ReceivedAt });
            entity.HasIndex(item => new { item.Status, item.NextAttemptAt });
        });
        builder.Entity<AutopilotRun>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.WaveKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.RunKey).HasMaxLength(200).IsRequired();
            entity.Property(item => item.State).HasMaxLength(40).IsRequired();
            entity.Property(item => item.BaseSha).HasMaxLength(64).IsRequired();
            entity.Property(item => item.CandidateSha).HasMaxLength(64).IsRequired();
            entity.Property(item => item.Branch).HasMaxLength(300).IsRequired();
            entity.Property(item => item.CorrelationId).HasMaxLength(120);
            entity.Property(item => item.HumanDecisionRequired).HasMaxLength(60);
            entity.Property(item => item.LastReason).HasMaxLength(400);
            entity.Property(item => item.LastStatusDetail).HasMaxLength(600);
            entity.HasIndex(item => item.WaveKey).IsUnique();
            entity.HasIndex(item => new { item.State, item.UpdatedAt });
        });
        builder.Entity<AutopilotWaveTask>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.WaveKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.TaskId).HasMaxLength(200).IsRequired();
            entity.Property(item => item.State).HasMaxLength(40).IsRequired();
            entity.Property(item => item.FailureClass).HasMaxLength(40);
            entity.Property(item => item.HumanDecisionKind).HasMaxLength(60);
            entity.Property(item => item.Branch).HasMaxLength(300);
            entity.Property(item => item.BaseSha).HasMaxLength(64);
            entity.Property(item => item.CandidateSha).HasMaxLength(64);
            entity.Property(item => item.EvidenceSummary).HasMaxLength(600);
            entity.Property(item => item.LastReason).HasMaxLength(400);
            entity.HasIndex(item => new { item.RunId, item.TaskId }).IsUnique();
            entity.HasIndex(item => new { item.State, item.UpdatedAt });
            entity.HasOne<AutopilotRun>().WithMany().HasForeignKey(item => item.RunId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<AutopilotGateEvaluation>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.WaveKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.GateKind).HasMaxLength(20).IsRequired();
            entity.Property(item => item.Outcome).HasMaxLength(20).IsRequired();
            entity.Property(item => item.CandidateSha).HasMaxLength(64).IsRequired();
            entity.Property(item => item.BaseSha).HasMaxLength(64).IsRequired();
            entity.Property(item => item.ReasonCode).HasMaxLength(80);
            entity.Property(item => item.Reason).HasMaxLength(500);
            entity.HasIndex(item => new { item.RunId, item.GateKind, item.CandidateSha }).IsUnique();
            entity.HasOne<AutopilotRun>().WithMany().HasForeignKey(item => item.RunId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<AutopilotReleaseHandoff>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.WaveKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.CandidateSha).HasMaxLength(64).IsRequired();
            entity.Property(item => item.BaseSha).HasMaxLength(64).IsRequired();
            entity.Property(item => item.Branch).HasMaxLength(300).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(30).IsRequired();
            entity.Property(item => item.SmokeStatus).HasMaxLength(20);
            entity.Property(item => item.SmokeReason).HasMaxLength(200);
            entity.Property(item => item.LastStatusDetail).HasMaxLength(600);
            entity.HasIndex(item => item.RunId).IsUnique();
            entity.HasOne<AutopilotRun>().WithMany().HasForeignKey(item => item.RunId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<AutopilotLock>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ResourceKey).HasMaxLength(240).IsRequired();
            entity.Property(item => item.OwnerToken).HasMaxLength(80).IsRequired();
            entity.Property(item => item.HeldBy).HasMaxLength(160);
            entity.HasIndex(item => item.ResourceKey).IsUnique();
            entity.HasIndex(item => item.ExpiresAt);
        });
        builder.Entity<AutopilotAuditEvent>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Action).HasMaxLength(80).IsRequired();
            entity.Property(item => item.TargetType).HasMaxLength(80).IsRequired();
            entity.Property(item => item.Outcome).HasMaxLength(30).IsRequired();
            entity.Property(item => item.Reason).HasMaxLength(400);
            entity.Property(item => item.StatusDetail).HasMaxLength(600);
            entity.Property(item => item.WaveKey).HasMaxLength(120);
            entity.Property(item => item.TaskId).HasMaxLength(200);
            entity.Property(item => item.RunState).HasMaxLength(40);
            entity.Property(item => item.TaskState).HasMaxLength(40);
            entity.Property(item => item.Branch).HasMaxLength(300);
            entity.Property(item => item.BaseSha).HasMaxLength(64);
            entity.Property(item => item.CandidateSha).HasMaxLength(64);
            entity.Property(item => item.RequestId).HasMaxLength(200);
            entity.HasIndex(item => new { item.CreatedAt, item.Action });
            entity.HasIndex(item => new { item.WaveKey, item.CreatedAt });
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(item => item.ActorUserId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<AutopilotControlState>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ControlKey).HasMaxLength(60).IsRequired();
            entity.Property(item => item.LastReason).HasMaxLength(400);
            entity.Property(item => item.LastActor).HasMaxLength(80);
            entity.HasIndex(item => item.ControlKey).IsUnique();
        });
        builder.Entity<AutopilotWaveLaunchBatch>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.SourceWaveKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.WaveKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.Status).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ReasonCode).HasMaxLength(120);
            entity.Property(item => item.LastStatusDetail).HasMaxLength(600);
            entity.Property(item => item.HumanDecisionRequired).HasMaxLength(60);
            entity.Property(item => item.BaseSha).HasMaxLength(64).IsRequired();
            entity.Property(item => item.Branch).HasMaxLength(300).IsRequired();
            entity.Property(item => item.PlanFingerprint).HasMaxLength(80).IsRequired();
            // One follow-on wave per source run and wave key: a duplicate completion
            // event or a replay can never launch a second batch for the same wave.
            entity.HasIndex(item => new { item.SourceRunId, item.WaveKey }).IsUnique();
            entity.HasIndex(item => new { item.Status, item.UpdatedAt });
            entity.HasOne<AutopilotRun>().WithMany().HasForeignKey(item => item.SourceRunId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<AutopilotWaveLaunchTask>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.SourceWaveKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.WaveKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.TaskKey).HasMaxLength(200).IsRequired();
            entity.Property(item => item.Title).HasMaxLength(300).IsRequired();
            entity.Property(item => item.BacklogItemKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.ExternalTaskId).HasMaxLength(200);
            entity.Property(item => item.ExternalRef).HasMaxLength(120);
            entity.Property(item => item.Status).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ReasonCode).HasMaxLength(120);
            entity.Property(item => item.LastStatusDetail).HasMaxLength(600);
            entity.Property(item => item.Branch).HasMaxLength(300);
            entity.Property(item => item.BaseSha).HasMaxLength(64);
            entity.HasIndex(item => new { item.BatchId, item.TaskKey }).IsUnique();
            entity.HasIndex(item => item.ExternalTaskId).IsUnique().HasFilter("\"ExternalTaskId\" IS NOT NULL");
            entity.HasIndex(item => new { item.Status, item.NextReconcileAt });
            entity.HasOne<AutopilotWaveLaunchBatch>().WithMany().HasForeignKey(item => item.BatchId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<AutopilotBacklogItem>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ItemKey).HasMaxLength(120).IsRequired();
            entity.Property(item => item.Title).HasMaxLength(300).IsRequired();
            entity.Property(item => item.AcceptanceSummary).HasMaxLength(2000);
            entity.Property(item => item.Kind).HasMaxLength(40).IsRequired();
            entity.Property(item => item.ApprovedBy).HasMaxLength(80);
            entity.Property(item => item.ApprovalNote).HasMaxLength(400);
            entity.Property(item => item.ConsumedByWaveKey).HasMaxLength(120);
            entity.HasIndex(item => item.ItemKey).IsUnique();
            entity.HasIndex(item => new { item.Approved, item.Kind, item.ConsumedByWaveKey });
        });

        // Academic Research Studio (integration commit for #1267): the Phase B evidence
        // lane and this lane's workflow tables keep their schema inside their own folders
        // behind Apply*Model extensions, so a later lane change never edits this body.
        builder.ApplyAcademicEvidenceModel();
        builder.ApplyAcademicIntegrationModel();
    }
}
