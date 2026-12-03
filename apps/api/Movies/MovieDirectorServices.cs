using System.Diagnostics;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Taslim.Api.Authorization;
using Taslim.Api.Domain;
using Taslim.Api.Generation;
using Taslim.Api.Persistence;
using Taslim.Api.Usage;

namespace Taslim.Api.Movies;

public interface IMovieDirectorService
{
    Task<DirectorProposalResponse?> CreateProposalAsync(Guid userId, Guid movieProjectId, DirectorProposalRequest request, CancellationToken cancellationToken = default);
    Task<DirectorProposalResponse?> GetProposalAsync(Guid userId, Guid proposalId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DirectorHistoryDto>?> GetHistoryAsync(Guid userId, Guid movieProjectId, CancellationToken cancellationToken = default);
    Task<DirectorProposalDto?> ApproveProposalAsync(Guid userId, Guid proposalId, CancellationToken cancellationToken = default);
    Task<DirectorProposalDto?> RejectProposalAsync(Guid userId, Guid proposalId, CancellationToken cancellationToken = default);
    Task<DirectorActionExecutionResponse?> ExecuteActionAsync(Guid userId, Guid actionId, CancellationToken cancellationToken = default);
}

public interface IDirectorActionExecutor
{
    string ActionType { get; }
    Task<DirectorActionExecution> ExecuteAsync(DirectorAction action, Guid executingUserId, CancellationToken cancellationToken = default);
}

public sealed record DirectorActionExecution(bool Succeeded, string? FailureCode, string SafeMessage, string? ResultJson, IReadOnlyList<string>? FailureReasonCodes = null);

public sealed class MovieDirectorContextAssembler(
    TaslimDbContext db,
    MovieWorldContinuityProjector worldContinuity,
    MovieStoryScenePlanningContextAssembler storyScenePlanning)
{
    private const int MaxSnapshotBytes = 100_000;
    private const int MaxOptionalBytes = 40_000;
    private const int MaxStoryScenes = 40;
    private const int MaxStoryElementsPerScene = 40;
    private const int MaxRelevantReferences = 12;
    private const int MaxCharacters = 32;
    private const int MaxWorldEntities = 128;

    public Task<DirectorContextAssemblyResult?> AssembleAsync(Guid userId, Guid movieProjectId, CancellationToken cancellationToken = default) =>
        AssembleAsync(userId, movieProjectId, new DirectorContextTargetRequest(), cancellationToken);

    /// <summary>
    /// Builds the smaller Story-to-scene planning context. This is deliberately separate from
    /// the existing Story Director context so scene planning does not receive project history,
    /// production state, or an unbounded Story snapshot.
    /// </summary>
    public Task<MovieStoryScenePlanningContextAssemblyResult?> AssembleStoryScenePlanningAsync(
        Guid movieProjectId,
        MovieStoryScenePlanningContextRequest? request = null,
        CancellationToken cancellationToken = default) =>
        storyScenePlanning.AssembleAsync(movieProjectId, request, cancellationToken);

    public Task<MovieStoryScenePlanningContextAssemblyResult?> AssembleScenePlanningAsync(
        Guid movieProjectId,
        MovieStoryScenePlanningContextRequest? request = null,
        CancellationToken cancellationToken = default) =>
        AssembleStoryScenePlanningAsync(movieProjectId, request, cancellationToken);

    public async Task<DirectorContextAssemblyResult?> AssembleAsync(Guid userId, Guid movieProjectId, DirectorContextTargetRequest request, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var targetType = NormalizeTargetType(request.TargetType);
        if (string.IsNullOrWhiteSpace(request.TargetType))
        {
            if (request.SelectedShotId.HasValue)
            {
                targetType = DirectorContextTargetTypes.Shot;
            }
            else if (request.SelectedSceneId.HasValue)
            {
                targetType = DirectorContextTargetTypes.Scene;
            }
        }
        var targetId = request.TargetId ?? request.SelectedShotId ?? request.SelectedSceneId;
        var movie = await db.MovieProjects.AsNoTracking().Include(item => item.Guide).ThenInclude(item => item.Revisions)
            .FirstOrDefaultAsync(item => item.Id == movieProjectId, cancellationToken);
        if (movie is null) return null;

        var lockedRevision = movie.Guide.LockedRevisionNumber is int lockedRevisionNumber
            ? movie.Guide.Revisions.FirstOrDefault(item => item.RevisionNumber == lockedRevisionNumber && item.Status == MovieGuideRevisionStatuses.Locked)
            : null;
        if (lockedRevision is null) return null;

        var target = await ResolveTargetAsync(movieProjectId, targetType, targetId, cancellationToken);
        if (target is null) throw new DirectorContextTargetException("The Director context target is not part of this movie project.");

        if (request.SelectedSceneId.HasValue && !await db.MovieScenes.AsNoTracking().AnyAsync(item => item.Id == request.SelectedSceneId && item.MovieProjectId == movieProjectId, cancellationToken))
            throw new DirectorContextTargetException("The selected scene is not part of this movie project.");
        if (request.SelectedShotId.HasValue && !await db.MovieShots.AsNoTracking().AnyAsync(item => item.Id == request.SelectedShotId && item.Scene.MovieProjectId == movieProjectId, cancellationToken))
            throw new DirectorContextTargetException("The selected shot is not part of this movie project.");
        if (request.SelectedSceneId.HasValue && request.SelectedShotId.HasValue && !await db.MovieShots.AsNoTracking().AnyAsync(item => item.Id == request.SelectedShotId && item.MovieSceneId == request.SelectedSceneId, cancellationToken))
            throw new DirectorContextTargetException("The selected shot does not belong to the selected scene.");

        var approvedStoryRevision = await db.MovieStoryRevisions.AsNoTracking()
            .Include(item => item.MovieStory)
            .FirstOrDefaultAsync(item => item.MovieStory.MovieProjectId == movieProjectId && item.MovieStory.ApprovedRevisionId == item.Id && item.Status == MovieStoryRevisionStatuses.Approved, cancellationToken);
        var selectedStoryRevision = target.StoryRevisionId.HasValue
            ? await db.MovieStoryRevisions.AsNoTracking().Include(item => item.MovieStory)
                .FirstOrDefaultAsync(item => item.Id == target.StoryRevisionId && item.MovieStory.MovieProjectId == movieProjectId && item.Status == MovieStoryRevisionStatuses.Approved, cancellationToken)
            : approvedStoryRevision;
        var storyRevision = selectedStoryRevision ?? approvedStoryRevision;
        var approvedStoryContext = storyRevision is null ? null : new DirectorStoryContext(
            storyRevision.Id, storyRevision.RevisionNumber, Bounded(storyRevision.Premise, 8_000), Bounded(storyRevision.Logline, 2_000),
            Bounded(storyRevision.Synopsis, 20_000), Bounded(storyRevision.Treatment, 40_000), storyRevision.Authorship);

        var sceneIds = await SelectSceneIdsAsync(movieProjectId, target, storyRevision, cancellationToken);
        var shotIds = await SelectShotIdsAsync(target, sceneIds, cancellationToken);
        var scenes = await db.MovieScenes.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && sceneIds.Contains(item.Id))
            .Include(item => item.Shots).OrderBy(item => item.Sequence).ThenBy(item => item.Id).ToListAsync(cancellationToken);
        var shots = scenes.SelectMany(item => item.Shots).Where(item => shotIds.Count == 0 || shotIds.Contains(item.Id)).OrderBy(item => item.Sequence).ThenBy(item => item.Id).ToArray();

        var relevantCharacterIds = await SelectCharacterIdsAsync(movieProjectId, scenes, shots, storyRevision?.Id, cancellationToken);
        var relevantLocationIds = await SelectLocationIdsAsync(movieProjectId, scenes, shots, cancellationToken);
        var characters = await db.MovieCharacters.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && relevantCharacterIds.Contains(item.Id))
            .Include(item => item.ContinuityLocks).Include(item => item.States).ThenInclude(item => item.ContinuityLocks)
            .OrderBy(item => item.Id).ToListAsync(cancellationToken);
        var locations = await db.MovieLocations.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && relevantLocationIds.Contains(item.Id))
            .OrderBy(item => item.Id).ToListAsync(cancellationToken);

        var usages = await db.MovieWorldUsages.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && sceneIds.Contains(item.MovieSceneId) && (item.MovieShotId == null || shotIds.Contains(item.MovieShotId.Value))).OrderBy(item => item.Id).ToListAsync(cancellationToken);
        var relevantWorldIds = usages.Select(item => (item.EntityType, item.EntityId)).ToHashSet();
        var world = await AssembleWorldAsync(movieProjectId, sceneIds, shotIds, relevantWorldIds, cancellationToken);
        var production = await AssembleProductionAsync(target, shots, cancellationToken);
        var collaboration = await AssembleCollaborationAsync(movieProjectId, target, sceneIds, shotIds, cancellationToken);
        var sceneContexts = scenes.Select(scene => new DirectorSceneContext(
            scene.Id, scene.Sequence, Bounded(scene.Title, 160), Bounded(scene.Summary, 8_000), scene.DurationSeconds, Bounded(scene.ContinuityNotes, 4_000),
            shots.Where(shot => shot.MovieSceneId == scene.Id).OrderBy(shot => shot.Sequence).ThenBy(shot => shot.Id).Select(ToShotContext).ToArray())).ToArray();
        var selectedSceneId = request.SelectedSceneId ?? target.SceneId;
        var selectedShotId = request.SelectedShotId ?? target.ShotId;
        var characterContexts = characters.OrderBy(item => item.Id).Select(item => new DirectorCharacterContext(
            Bounded(item.Name, 160), Bounded(item.Description, 8_000), Bounded(item.Appearance, 4_000), Bounded(item.ContinuityNotes, 4_000),
            item.ContinuityLocks.Where(lockItem => lockItem.MovieCharacterStateId is null).OrderBy(item => item.FieldKey).ThenBy(item => item.Id).Select(item => new DirectorLockedFactContext(Bounded(item.FieldKey, 120), Bounded(item.LockedValue, 8_000), null, item.Id)).Concat(
                item.States.SelectMany(state => state.ContinuityLocks.OrderBy(lockItem => lockItem.FieldKey).ThenBy(lockItem => lockItem.Id).Select(lockItem => new DirectorLockedFactContext(Bounded(lockItem.FieldKey, 120), Bounded(lockItem.LockedValue, 8_000), state.Id, lockItem.Id)))).ToArray(), item.Id,
            item.States.OrderByDescending(state => state.UpdatedAt).ThenBy(state => state.Id).Take(8).Select(state => new DirectorCharacterStateContext(
                state.Id, Bounded(state.Key, 120), Bounded(state.Label, 500), Bounded(state.Wardrobe, 1_200), Bounded(state.AgeOrTimeState, 500), Bounded(state.Appearance, 1_200),
                Bounded(state.InjuryOrCondition, 1_200), Bounded(state.LocationOrStoryState, 1_200), Bounded(state.ContinuityNotes, 1_200),
                state.ContinuityLocks.OrderBy(lockItem => lockItem.FieldKey).ThenBy(lockItem => lockItem.Id).Select(lockItem => new DirectorLockedFactContext(Bounded(lockItem.FieldKey, 120), Bounded(lockItem.LockedValue, 8_000), state.Id, lockItem.Id)).ToArray())).ToArray())).ToArray();
        var locationContexts = locations.OrderBy(item => item.Id).Select(item => new DirectorLocationContext(Bounded(item.Name, 160), Bounded(item.Description, 8_000), Bounded(item.VisualContinuityNotes, 4_000), item.Id)).ToArray();
        var guide = BuildLockedGuideContext(lockedRevision, scenes, shots, characterContexts.Length > 0, world.Entities.Count > 0 || world.Facts.Count > 0 || world.Locks.Count > 0);
        var provenance = BuildProvenance(lockedRevision, storyRevision, target, characters, world, production, collaboration);
        var targetDto = new DirectorContextTargetDto(target.Type, target.Id, target.StoryRevisionId, target.SceneId, target.ShotId, target.ProductionVersionId, target.TakeId);
        var contextWithoutBudget = new DirectorContextDto(
            movie.Id, movie.WorkspaceId, Bounded(movie.Title, 160), Bounded(movie.Description, 8_000), movie.DurationSeconds, Bounded(movie.AspectRatio, 20), Bounded(movie.Style, 100), Bounded(movie.Language, 5),
            guide, sceneContexts, characterContexts, locationContexts, DateTime.UnixEpoch, Target: targetDto, ApprovedStory: approvedStoryContext, World: world, Production: production, Collaboration: collaboration, Provenance: provenance,
            RoomContext: DirectorRoomAwareness.Build(request.Room, true, selectedSceneId, selectedShotId, targetDto, sceneContexts, production));

        var criticalJson = JsonSerializer.Serialize(new { contextWithoutBudget.Guide, contextWithoutBudget.ApprovedStory, world.Locks, world.Facts, lockedCast = characterContexts.Select(item => new { item.Id, item.LockedFacts }) }, DirectorJson.Options);
        var criticalBytes = Encoding.UTF8.GetByteCount(criticalJson);
        if (criticalBytes > MaxSnapshotBytes - MaxOptionalBytes) throw new DirectorContextBudgetException("Locked Director context facts exceed the maximum context budget.");
        var materialContext = contextWithoutBudget;
        var materialJson = JsonSerializer.Serialize(materialContext, DirectorJson.Options);
        var materialBytes = Encoding.UTF8.GetByteCount(materialJson);
        var optionalMaterialTrimmed = false;
        if (materialBytes > MaxSnapshotBytes || Math.Max(0, materialBytes - criticalBytes) > MaxOptionalBytes)
        {
            materialContext = TrimOptionalMaterial(materialContext);
            optionalMaterialTrimmed = true;
        }
        var context = materialContext with { Budget = new DirectorContextBudgetDto(MaxSnapshotBytes, 0, criticalBytes, 0, true, optionalMaterialTrimmed) };
        var snapshotJson = string.Empty;
        var usedBytes = 0;
        for (var iteration = 0; iteration < 4; iteration++)
        {
            snapshotJson = JsonSerializer.Serialize(context, DirectorJson.Options);
            usedBytes = Encoding.UTF8.GetByteCount(snapshotJson);
            context = materialContext with { Budget = new DirectorContextBudgetDto(MaxSnapshotBytes, usedBytes, criticalBytes, Math.Max(0, usedBytes - criticalBytes), true, optionalMaterialTrimmed) };
        }
        snapshotJson = JsonSerializer.Serialize(context, DirectorJson.Options);
        usedBytes = Encoding.UTF8.GetByteCount(snapshotJson);
        if (usedBytes != context.Budget!.UsedBytes)
        {
            context = context with { Budget = context.Budget with { UsedBytes = usedBytes, OptionalBytes = Math.Max(0, usedBytes - criticalBytes) } };
            snapshotJson = JsonSerializer.Serialize(context, DirectorJson.Options);
            usedBytes = Encoding.UTF8.GetByteCount(snapshotJson);
        }
        if (Math.Max(0, usedBytes - criticalBytes) > MaxOptionalBytes || usedBytes > MaxSnapshotBytes) throw new DirectorContextBudgetException("Director context exceeds its deterministic bounded budget; critical locked facts were not truncated.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotJson))).ToLowerInvariant();
        stopwatch.Stop();
        return new DirectorContextAssemblyResult(context, snapshotJson, hash, stopwatch.ElapsedMilliseconds);
    }

    private static DirectorContextDto TrimOptionalMaterial(DirectorContextDto context) => context with
    {
        Description = Bounded(context.Description, 2_000),
        ApprovedStory = context.ApprovedStory is null ? null : context.ApprovedStory with
        {
            Premise = Bounded(context.ApprovedStory.Premise, 2_000),
            Logline = Bounded(context.ApprovedStory.Logline, 1_000),
            Synopsis = Bounded(context.ApprovedStory.Synopsis, 4_000),
            Treatment = Bounded(context.ApprovedStory.Treatment, 6_000),
        },
        Scenes = context.Scenes.Select(scene => scene with
        {
            Summary = Bounded(scene.Summary, 2_000),
            ContinuityNotes = Bounded(scene.ContinuityNotes, 1_500),
            Shots = scene.Shots.Select(shot => shot with
            {
                Description = Bounded(shot.Description, 3_000),
                CameraAndFraming = Bounded(shot.CameraAndFraming, 1_000),
                CameraMotion = Bounded(shot.CameraMotion, 1_000),
                Narration = Bounded(shot.Narration, 2_000),
                Dialogue = Bounded(shot.Dialogue, 2_000),
                VisualContinuityNotes = Bounded(shot.VisualContinuityNotes, 1_500),
                CinematographyJson = Bounded(shot.CinematographyJson, 8_000),
            }).ToArray(),
        }).ToArray(),
        Characters = context.Characters.Select(character => character with
        {
            Description = Bounded(character.Description, 2_000),
            Appearance = Bounded(character.Appearance, 1_500),
            ContinuityNotes = Bounded(character.ContinuityNotes, 1_500),
            States = character.States?.Select(state => state with
            {
                Label = Bounded(state.Label, 250),
                Wardrobe = Bounded(state.Wardrobe, 600),
                AgeOrTimeState = Bounded(state.AgeOrTimeState, 250),
                Appearance = Bounded(state.Appearance, 600),
                InjuryOrCondition = Bounded(state.InjuryOrCondition, 600),
                LocationOrStoryState = Bounded(state.LocationOrStoryState, 600),
                ContinuityNotes = Bounded(state.ContinuityNotes, 600),
            }).ToArray(),
        }).ToArray(),
        Locations = context.Locations.Select(location => location with
        {
            Description = Bounded(location.Description, 2_000),
            VisualContinuityNotes = Bounded(location.VisualContinuityNotes, 1_500),
        }).ToArray(),
        Guide = context.Guide with
        {
            VisualLanguage = Bounded(context.Guide.VisualLanguage, 800),
            CameraLanguage = Bounded(context.Guide.CameraLanguage, 800),
            ColorAndLighting = Bounded(context.Guide.ColorAndLighting, 800),
            SoundAndNarration = Bounded(context.Guide.SoundAndNarration, 800),
            ContinuityRules = Bounded(context.Guide.ContinuityRules, 1_500),
            CinematographyBibleJson = Bounded(context.Guide.CinematographyBibleJson, 12_000),
        },
        World = context.World is null ? null : context.World with
        {
            Entities = context.World.Entities.Select(entity => entity with
            {
                Description = Bounded(entity.Description, 1_500),
                ContinuityNotes = Bounded(entity.ContinuityNotes, 1_000),
            }).ToArray(),
        },
        Production = context.Production is null ? null : context.Production with { CompositionJson = Bounded(context.Production.CompositionJson, 8_000) },
        Collaboration = context.Collaboration is null ? null : context.Collaboration with
        {
            Reviews = context.Collaboration.Reviews.Select(review => review with { DecisionNote = Bounded(review.DecisionNote, 1_000) }).ToArray(),
            Assignments = context.Collaboration.Assignments.Select(assignment => assignment with { Title = Bounded(assignment.Title, 500) }).ToArray(),
        },
    };

    public async Task<(DirectorStoryBoundedContextDto Context, string SnapshotJson, string SnapshotHash)?> AssembleStoryAsync(Guid movieProjectId, Guid? targetSceneId, Guid? targetElementId, CancellationToken cancellationToken = default)
    {
        var movie = await db.MovieProjects.AsNoTracking()
            .Include(item => item.Guide).ThenInclude(item => item.Revisions)
            .Include(item => item.Scenes).ThenInclude(item => item.Shots)
            .Include(item => item.Characters).ThenInclude(item => item.States).ThenInclude(item => item.ContinuityLocks)
            .Include(item => item.Characters).ThenInclude(item => item.ContinuityLocks)
            .Include(item => item.Locations)
            .FirstOrDefaultAsync(item => item.Id == movieProjectId, cancellationToken);
        if (movie is null) return null;
        var lockedRevision = movie.Guide.LockedRevisionNumber is int revisionNumber
            ? movie.Guide.Revisions.FirstOrDefault(item => item.RevisionNumber == revisionNumber && item.Status == MovieGuideRevisionStatuses.Locked)
            : null;
        if (lockedRevision is null) return null;

        var story = await db.MovieStories.AsNoTracking()
            .Include(item => item.Revisions).ThenInclude(item => item.Scenes).ThenInclude(item => item.Elements)
            .FirstOrDefaultAsync(item => item.MovieProjectId == movieProjectId, cancellationToken);
        var current = story?.CurrentRevisionId is Guid currentId ? story.Revisions.FirstOrDefault(item => item.Id == currentId) : null;
        var approved = story?.ApprovedRevisionId is Guid approvedId ? story.Revisions.FirstOrDefault(item => item.Id == approvedId && item.Status == MovieStoryRevisionStatuses.Approved) : null;
        var currentContext = current is null ? null : ToStoryRevisionContext(current);
        var approvedContext = approved is null ? null : ToStoryRevisionContext(approved);
        var target = currentContext?.Scenes.FirstOrDefault(item => item.Id == targetSceneId)
            ?? approvedContext?.Scenes.FirstOrDefault(item => item.Id == targetSceneId);
        if (targetSceneId.HasValue && target is null) throw new DirectorContextTargetException("The Director Story scene target is not part of this movie project.");
        if (targetElementId.HasValue && (currentContext?.Scenes.SelectMany(item => item.Elements).All(item => item.Id != targetElementId.Value) ?? true)
            && (approvedContext?.Scenes.SelectMany(item => item.Elements).All(item => item.Id != targetElementId.Value) ?? true))
            throw new DirectorContextTargetException("The Director Story passage target is not part of this movie project.");
        var movieScenes = movie.Scenes.OrderBy(item => item.Sequence).Take(MaxStoryScenes).Select(scene => new DirectorSceneContext(scene.Id, scene.Sequence, Limit(scene.Title, 160), Limit(scene.Summary, 1_200), scene.DurationSeconds, Limit(scene.ContinuityNotes, 1_200), [])).ToArray();
        var worldSnapshot = await worldContinuity.ProjectAsync(movieProjectId, cancellationToken: cancellationToken);
        var worldContext = worldSnapshot is null ? null : ToStoryWorldContext(worldSnapshot);
        var lockedSections = new[]
        {
            new DirectorGuideSectionContext(MovieGuideSectionTypes.StoryBible, Limit(lockedRevision.StoryBibleJson, 8_000)),
            new DirectorGuideSectionContext(MovieGuideSectionTypes.CharacterBibleReferences, Limit(lockedRevision.CharacterBibleReferencesJson, 8_000)),
            new DirectorGuideSectionContext(MovieGuideSectionTypes.WorldBibleReferences, Limit(lockedRevision.WorldBibleReferencesJson, 8_000)),
            new DirectorGuideSectionContext(MovieGuideSectionTypes.ContinuityBible, Limit(lockedRevision.ContinuityBibleJson, 8_000)),
        };
        var context = new DirectorStoryBoundedContextDto(
            movie.Id,
            movie.WorkspaceId,
            Limit(movie.Description, 8_000),
            new DirectorGuideContext(Limit(movie.Guide.VisualLanguage, 2_000), Limit(movie.Guide.CameraLanguage, 2_000), Limit(movie.Guide.ColorAndLighting, 2_000), Limit(movie.Guide.SoundAndNarration, 2_000), Limit(movie.Guide.ContinuityRules, 4_000), lockedRevision.RevisionNumber, true, Limit(lockedRevision.CinematographyBibleJson, 8_000), lockedSections),
            currentContext,
            approvedContext,
            target,
            movieScenes,
            movie.Characters.OrderBy(item => item.CreatedAt).Take(MaxRelevantReferences).Select(item => new DirectorCharacterContext(
                Limit(item.Name, 160), Limit(item.Description, 1_200), Limit(item.Appearance, 1_200), Limit(item.ContinuityNotes, 1_200),
                item.ContinuityLocks.OrderBy(lockItem => lockItem.FieldKey).Select(lockItem => new DirectorLockedFactContext(Limit(lockItem.FieldKey, 120), Limit(lockItem.LockedValue, 2_000), null, lockItem.Id)).Concat(
                    item.States.SelectMany(state => state.ContinuityLocks.OrderBy(lockItem => lockItem.FieldKey).Select(lockItem => new DirectorLockedFactContext(Limit(lockItem.FieldKey, 120), Limit(lockItem.LockedValue, 2_000), state.Id, lockItem.Id)))).ToArray(), item.Id,
                item.States.OrderBy(state => state.UpdatedAt).Take(8).Select(state => new DirectorCharacterStateContext(state.Id, Limit(state.Key, 120), Limit(state.Label, 500), Limit(state.Wardrobe, 1_200), Limit(state.AgeOrTimeState, 500), Limit(state.Appearance, 1_200), Limit(state.InjuryOrCondition, 1_200), Limit(state.LocationOrStoryState, 1_200), Limit(state.ContinuityNotes, 1_200))).ToArray())).ToArray(),
            movie.Locations.OrderBy(item => item.CreatedAt).Take(MaxRelevantReferences).Select(item => new DirectorLocationContext(Limit(item.Name, 160), Limit(item.Description, 1_200), Limit(item.VisualContinuityNotes, 1_200))).ToArray(),
            DateTime.UnixEpoch, DurationSeconds: movie.DurationSeconds, Language: movie.Language, World: worldContext);
        var snapshotJson = JsonSerializer.Serialize(context, DirectorJson.Options);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(snapshotJson))).ToLowerInvariant();
        return (context, snapshotJson, hash);
    }

    private static DirectorWorldContext ToStoryWorldContext(MovieWorldContinuitySnapshotDto snapshot)
    {
        var lockedEntityIds = snapshot.Locks.Where(item => item.EntityId.HasValue).Select(item => item.EntityId!.Value).ToHashSet();
        var entities = snapshot.Locations.Select(item => new DirectorWorldEntityContext(item.Id, MovieWorldEntityTypes.Location, item.Name, item.Description, item.VisualContinuityNotes, null, lockedEntityIds.Contains(item.Id)))
            .Concat(snapshot.Sets.Select(item => new DirectorWorldEntityContext(item.Id, MovieWorldEntityTypes.Set, item.Name, item.Description, item.ContinuityNotes, null, lockedEntityIds.Contains(item.Id))))
            .Concat(snapshot.Props.Select(item => new DirectorWorldEntityContext(item.Id, MovieWorldEntityTypes.Prop, item.Name, item.Description, item.ContinuityNotes, null, lockedEntityIds.Contains(item.Id))))
            .OrderBy(item => item.EntityType).ThenBy(item => item.Id).ToArray();
        return new DirectorWorldContext(
            entities,
            snapshot.Facts.Select(item => new DirectorContinuityFactContext(item.Id, item.ScopeType, item.ScopeId, item.FactKey, item.FactValue, item.Notes, item.ScopeType == MovieWorldScopes.Project || item.ScopeId is Guid scopeId && lockedEntityIds.Contains(scopeId))).ToArray(),
            snapshot.Locks.Select(item => new DirectorContinuityLockContext(item.Id, item.EntityType, item.EntityId, item.FieldName, item.LockedValue, item.Strength, item.Reason)).ToArray(),
            snapshot.Warnings);
    }

    private static DirectorStoryRevisionContext ToStoryRevisionContext(MovieStoryRevision revision) => new(
        revision.Id, revision.RevisionNumber, revision.Status, revision.Authorship,
        Limit(revision.Premise, 8_000), Limit(revision.Logline, 2_000), Limit(revision.Synopsis, 8_000), Limit(revision.Treatment, 8_000),
        revision.Scenes.OrderBy(item => item.Ordinal).Take(MaxStoryScenes).Select(scene => new DirectorScreenplaySceneContext(
            scene.Id, scene.MovieSceneId, Limit(scene.SceneIdentifier, 80), scene.ActNumber, scene.SequenceNumber, Limit(scene.Slugline, 500), Limit(scene.Synopsis, 2_000),
            scene.Elements.OrderBy(item => item.Ordinal).Take(MaxStoryElementsPerScene).Select(element => new DirectorScreenplayElementContext(element.Id, element.ElementType, Limit(element.Content, 6_000), Limit(element.CharacterName, 160), Limit(element.Parenthetical, 500))).ToArray())).ToArray());

    private static string Limit(string? value, int maximum) => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Length <= maximum ? value : value[..maximum];
    private async Task<DirectorResolvedTarget?> ResolveTargetAsync(Guid movieProjectId, string targetType, Guid? targetId, CancellationToken cancellationToken)
    {
        var id = targetId ?? movieProjectId;
        return targetType switch
        {
            DirectorContextTargetTypes.Project when id == movieProjectId => new(targetType, id, null, null, null, null, null),
            DirectorContextTargetTypes.StoryRevision => await db.MovieStoryRevisions.AsNoTracking().Where(item => item.Id == id && item.MovieStory.MovieProjectId == movieProjectId && item.Status == MovieStoryRevisionStatuses.Approved).Select(item => new DirectorResolvedTarget(targetType, item.Id, item.Id, null, null, null, null)).FirstOrDefaultAsync(cancellationToken),
            DirectorContextTargetTypes.Scene => await db.MovieScenes.AsNoTracking().Where(item => item.Id == id && item.MovieProjectId == movieProjectId).Select(item => new DirectorResolvedTarget(targetType, item.Id, null, item.Id, null, null, null)).FirstOrDefaultAsync(cancellationToken),
            DirectorContextTargetTypes.Shot => await db.MovieShots.AsNoTracking().Where(item => item.Id == id && item.Scene.MovieProjectId == movieProjectId).Select(item => new DirectorResolvedTarget(targetType, item.Id, null, item.MovieSceneId, item.Id, null, null)).FirstOrDefaultAsync(cancellationToken),
            DirectorContextTargetTypes.StoryboardVersion => await db.MovieProductionVersions.AsNoTracking().Where(item => item.Id == id && (item.Stage == MovieProductionStages.StoryboardCandidate || item.Stage == MovieProductionStages.ApprovedStoryboard) && item.MovieShot.Scene.MovieProjectId == movieProjectId).Select(item => new DirectorResolvedTarget(targetType, item.Id, null, item.MovieShot.MovieSceneId, item.MovieShotId, item.Id, null)).FirstOrDefaultAsync(cancellationToken),
            DirectorContextTargetTypes.ProductionVersion => await db.MovieProductionVersions.AsNoTracking().Where(item => item.Id == id && item.MovieShot.Scene.MovieProjectId == movieProjectId).Select(item => new DirectorResolvedTarget(targetType, item.Id, null, item.MovieShot.MovieSceneId, item.MovieShotId, item.Id, null)).FirstOrDefaultAsync(cancellationToken),
            DirectorContextTargetTypes.Take => await db.MovieTakes.AsNoTracking().Where(item => item.Id == id && item.MovieShot.Scene.MovieProjectId == movieProjectId).Select(item => new DirectorResolvedTarget(targetType, item.Id, null, item.MovieShot.MovieSceneId, item.MovieShotId, null, item.Id)).FirstOrDefaultAsync(cancellationToken),
            _ => null,
        };
    }

    private async Task<IReadOnlySet<Guid>> SelectSceneIdsAsync(Guid movieProjectId, DirectorResolvedTarget target, MovieStoryRevision? storyRevision, CancellationToken cancellationToken)
    {
        if (target.SceneId.HasValue) return new HashSet<Guid> { target.SceneId.Value };
        if (target.Type == DirectorContextTargetTypes.StoryRevision && storyRevision is not null)
        {
            var linked = await db.MovieScreenplayScenes.AsNoTracking().Where(item => item.MovieStoryRevisionId == storyRevision.Id && item.MovieSceneId.HasValue).Select(item => item.MovieSceneId!.Value).ToListAsync(cancellationToken);
            if (linked.Count > 0) return linked.ToHashSet();
        }
        return (await db.MovieScenes.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId).OrderBy(item => item.Sequence).ThenBy(item => item.Id).Select(item => item.Id).ToListAsync(cancellationToken)).ToHashSet();
    }

    private async Task<IReadOnlySet<Guid>> SelectShotIdsAsync(DirectorResolvedTarget target, IReadOnlySet<Guid> sceneIds, CancellationToken cancellationToken)
    {
        if (target.ShotId.HasValue) return new HashSet<Guid> { target.ShotId.Value };
        return (await db.MovieShots.AsNoTracking().Where(item => sceneIds.Contains(item.MovieSceneId)).Select(item => item.Id).ToListAsync(cancellationToken)).ToHashSet();
    }

    private async Task<IReadOnlySet<Guid>> SelectCharacterIdsAsync(Guid movieProjectId, IReadOnlyList<MovieScene> scenes, IReadOnlyList<MovieShot> shots, Guid? storyRevisionId, CancellationToken cancellationToken)
    {
        var ids = new HashSet<Guid>();
        var targetText = string.Join(" ", scenes.SelectMany(scene => new[] { scene.Title, scene.Summary, scene.Narration, scene.Dialogue }).Concat(shots.SelectMany(shot => new[] { shot.Description, shot.Subjects, shot.Narration, shot.Dialogue, shot.VisualContinuityNotes })).Where(item => !string.IsNullOrWhiteSpace(item)));
        if (storyRevisionId.HasValue)
        {
            var sceneIds = scenes.Select(item => item.Id).ToArray();
            var screenplayNames = await db.MovieScreenplayElements.AsNoTracking().Where(item => item.Scene.MovieStoryRevisionId == storyRevisionId && item.Scene.MovieSceneId.HasValue && sceneIds.Contains(item.Scene.MovieSceneId.Value) && item.CharacterName != null).Select(item => item.CharacterName!).ToListAsync(cancellationToken);
            targetText = $"{targetText} {string.Join(" ", screenplayNames)}";
        }
        var candidates = await db.MovieCharacters.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId)
            .OrderBy(item => item.Id).Select(item => new { item.Id, item.Name }).ToListAsync(cancellationToken);
        var candidateIds = candidates.Select(item => item.Id).ToHashSet();
        foreach (var subjectId in shots.SelectMany(item => MovieShotReadiness.ParseSubjectCharacterIds(item.SubjectCharacterIdsJson)))
            if (candidateIds.Contains(subjectId)) ids.Add(subjectId);
        foreach (var candidate in candidates.Where(item => ContainsEstablishedName(targetText, item.Name))) ids.Add(candidate.Id);
        return ids.OrderBy(item => item).Take(MaxCharacters).ToHashSet();
    }

    private async Task<IReadOnlySet<Guid>> SelectLocationIdsAsync(Guid movieProjectId, IReadOnlyList<MovieScene> scenes, IReadOnlyList<MovieShot> shots, CancellationToken cancellationToken)
    {
        var sceneIds = scenes.Select(item => item.Id).ToHashSet();
        var shotIds = shots.Select(item => item.Id).ToHashSet();
        var usages = await db.MovieWorldUsages.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && sceneIds.Contains(item.MovieSceneId) && (item.MovieShotId == null || shotIds.Contains(item.MovieShotId.Value)) && item.EntityType == MovieWorldEntityTypes.Location).Select(item => item.EntityId).ToListAsync(cancellationToken);
        return usages.ToHashSet();
    }

    private async Task<DirectorWorldContext> AssembleWorldAsync(Guid movieProjectId, IReadOnlySet<Guid> sceneIds, IReadOnlySet<Guid> shotIds, IReadOnlySet<(string EntityType, Guid EntityId)> relevantWorldIds, CancellationToken cancellationToken)
    {
        var boundedWorldIds = relevantWorldIds.OrderBy(item => item.EntityType).ThenBy(item => item.EntityId).Take(MovieWorldContinuityLimits.MaxUsages).ToArray();
        var locationIds = boundedWorldIds.Where(item => item.EntityType == MovieWorldEntityTypes.Location).Select(item => item.EntityId).ToHashSet();
        var setIds = boundedWorldIds.Where(item => item.EntityType == MovieWorldEntityTypes.Set).Select(item => item.EntityId).ToHashSet();
        var propIds = boundedWorldIds.Where(item => item.EntityType == MovieWorldEntityTypes.Prop).Select(item => item.EntityId).ToHashSet();
        var entityIds = boundedWorldIds.Select(item => item.EntityId).ToArray();
        var sceneIdArray = sceneIds.ToArray();
        var shotIdArray = shotIds.ToArray();
        var locations = await db.MovieLocations.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && locationIds.Contains(item.Id)).OrderBy(item => item.Id).Take(MovieWorldContinuityLimits.MaxLocations).Select(item => new DirectorWorldEntityContext(item.Id, MovieWorldEntityTypes.Location, item.Name, item.Description, item.VisualContinuityNotes, null, false)).ToListAsync(cancellationToken);
        var sets = await db.MovieSets.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && setIds.Contains(item.Id)).OrderBy(item => item.Id).Take(MovieWorldContinuityLimits.MaxSets).Select(item => new DirectorWorldEntityContext(item.Id, MovieWorldEntityTypes.Set, item.Name, item.Description, item.ContinuityNotes, null, false)).ToListAsync(cancellationToken);
        var props = await db.MovieProps.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && propIds.Contains(item.Id)).OrderBy(item => item.Id).Take(MovieWorldContinuityLimits.MaxProps).Select(item => new DirectorWorldEntityContext(item.Id, MovieWorldEntityTypes.Prop, item.Name, item.Description, item.ContinuityNotes, null, false)).ToListAsync(cancellationToken);
        var parentLocationIds = await db.MovieSets.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && setIds.Contains(item.Id) && item.MovieLocationId.HasValue).Select(item => item.MovieLocationId!.Value).ToListAsync(cancellationToken);
        locationIds.UnionWith(parentLocationIds);
        if (parentLocationIds.Count > 0)
        {
            locations = await db.MovieLocations.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && locationIds.Contains(item.Id)).OrderBy(item => item.Id).Take(MovieWorldContinuityLimits.MaxLocations).Select(item => new DirectorWorldEntityContext(item.Id, MovieWorldEntityTypes.Location, item.Name, item.Description, item.VisualContinuityNotes, null, false)).ToListAsync(cancellationToken);
            entityIds = boundedWorldIds.Select(item => item.EntityId).Concat(parentLocationIds).Distinct().ToArray();
        }
        var usages = await db.MovieWorldUsages.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && sceneIds.Contains(item.MovieSceneId) && (item.MovieShotId == null || shotIds.Contains(item.MovieShotId.Value))).ToListAsync(cancellationToken);
        var references = await db.MovieWorldReferenceLinks.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && entityIds.Contains(item.EntityId)).OrderBy(item => item.Reference.Id).ThenBy(item => item.Id).Select(item => new DirectorWorldEntityContext(item.Reference.Id, "reference", item.Reference.Name, item.Reference.Description ?? string.Empty, null, item.Role, false)).ToListAsync(cancellationToken);
        var entities = locations.Concat(sets).Concat(props).Concat(references)
            .GroupBy(item => (item.EntityType, item.Id)).Select(group => group.First())
            .Select(entity => entity with { Role = entity.Role ?? usages.FirstOrDefault(item => item.EntityType == entity.EntityType && item.EntityId == entity.Id)?.Role })
            .OrderBy(item => item.EntityType).ThenBy(item => item.Id).Take(MaxWorldEntities).ToArray();
        var facts = await db.MovieContinuityFacts.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && (item.ScopeType == MovieWorldScopes.Project || (item.ScopeId.HasValue && (sceneIdArray.Contains(item.ScopeId.Value) || shotIdArray.Contains(item.ScopeId.Value) || entityIds.Contains(item.ScopeId.Value)))))
            .OrderBy(item => item.ScopeType).ThenBy(item => item.ScopeId).ThenBy(item => item.FactKey).ThenBy(item => item.Id).Take(MovieWorldContinuityLimits.MaxFacts)
            .Select(item => new DirectorContinuityFactContext(item.Id, item.ScopeType, item.ScopeId, item.FactKey, item.FactValue, item.Notes, false)).ToListAsync(cancellationToken);
        var locks = await db.MovieContinuityLocks.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && item.ReleasedAt == null && (item.EntityType == MovieWorldScopes.Project || (item.EntityId.HasValue && (sceneIdArray.Contains(item.EntityId.Value) || shotIdArray.Contains(item.EntityId.Value) || entityIds.Contains(item.EntityId.Value)))))
            .OrderBy(item => item.EntityType).ThenBy(item => item.EntityId).ThenBy(item => item.FieldName).ThenBy(item => item.Id).Take(MovieWorldContinuityLimits.MaxLocks)
            .Select(item => new DirectorContinuityLockContext(item.Id, item.EntityType, item.EntityId, item.FieldName, item.LockedValue, item.Strength, item.Reason)).ToListAsync(cancellationToken);
        var lockedEntityIds = locks.Where(item => item.EntityId.HasValue).Select(item => item.EntityId!.Value).ToHashSet();
        return new DirectorWorldContext(entities.Select(item => item with { IsLocked = lockedEntityIds.Contains(item.Id) }).ToArray(), facts.Select(item => item with { IsLocked = item.ScopeType == MovieWorldScopes.Project || (item.ScopeId.HasValue && lockedEntityIds.Contains(item.ScopeId.Value)) }).ToArray(), locks);
    }

    private async Task<DirectorProductionContext?> AssembleProductionAsync(DirectorResolvedTarget target, IReadOnlyList<MovieShot> shots, CancellationToken cancellationToken)
    {
        var shotId = target.ShotId ?? shots.FirstOrDefault()?.Id;
        if (!shotId.HasValue) return null;
        var version = target.ProductionVersionId.HasValue ? await db.MovieProductionVersions.AsNoTracking().FirstOrDefaultAsync(item => item.Id == target.ProductionVersionId && item.MovieShotId == shotId, cancellationToken) : null;
        var take = target.TakeId.HasValue ? await db.MovieTakes.AsNoTracking().FirstOrDefaultAsync(item => item.Id == target.TakeId && item.MovieShotId == shotId, cancellationToken) : null;
        var shot = shots.FirstOrDefault(item => item.Id == shotId);
        return new DirectorProductionContext(shotId, shot?.ProductionStage, version?.Id, version?.Stage, version?.Status, Bounded(version?.CompositionJson, 20_000), take?.Id, take?.Status, take?.QualityLevel);
    }

    private async Task<DirectorCollaborationContext> AssembleCollaborationAsync(Guid movieProjectId, DirectorResolvedTarget target, IReadOnlySet<Guid> sceneIds, IReadOnlySet<Guid> shotIds, CancellationToken cancellationToken)
    {
        var sceneIdArray = sceneIds.ToArray();
        var shotIdArray = shotIds.ToArray();
        var reviews = await db.MovieReviews.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && ((item.TargetType == MovieCollaborationTargetTypes.Project && item.TargetId == movieProjectId) || (item.TargetType == MovieCollaborationTargetTypes.Scene && sceneIdArray.Contains(item.TargetId)) || (item.TargetType == MovieCollaborationTargetTypes.Shot && shotIdArray.Contains(item.TargetId)))).OrderBy(item => item.Id).Take(50).Select(item => new DirectorReviewContext(item.Id, item.TargetType, item.TargetId, item.Status, item.IsFinal, item.DecisionNote)).ToListAsync(cancellationToken);
        var assignments = await db.MovieProductionAssignments.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && ((item.TargetType == MovieCollaborationTargetTypes.Project && item.TargetId == movieProjectId) || (item.TargetType == MovieCollaborationTargetTypes.Scene && sceneIdArray.Contains(item.TargetId)) || (item.TargetType == MovieCollaborationTargetTypes.Shot && shotIdArray.Contains(item.TargetId)))).OrderBy(item => item.Id).Take(50).Select(item => new DirectorAssignmentContext(item.Id, item.TargetType, item.TargetId, item.Status, item.Title)).ToListAsync(cancellationToken);
        var comments = await db.MovieComments.AsNoTracking().Where(item => item.MovieProjectId == movieProjectId && ((item.TargetType == MovieCollaborationTargetTypes.Project && item.TargetId == movieProjectId) || (item.TargetType == MovieCollaborationTargetTypes.Scene && sceneIdArray.Contains(item.TargetId)) || (item.TargetType == MovieCollaborationTargetTypes.Shot && shotIdArray.Contains(item.TargetId)))).OrderBy(item => item.Id).Take(50).Select(item => new DirectorCommentContext(item.Id, item.TargetType, item.TargetId, item.ResolvedAt.HasValue)).ToListAsync(cancellationToken);
        return new DirectorCollaborationContext(reviews, assignments, comments);
    }

    private static IReadOnlyList<DirectorContextSourceDto> BuildProvenance(MovieGuideRevision guide, MovieStoryRevision? story, DirectorResolvedTarget target, IReadOnlyList<MovieCharacter> characters, DirectorWorldContext world, DirectorProductionContext? production, DirectorCollaborationContext collaboration)
    {
        var sources = new List<DirectorContextSourceDto>
        {
            new DirectorContextSourceDto("guide_revision", guide.Id, $"revision:{guide.RevisionNumber}", true, "critical"),
            new DirectorContextSourceDto("target", target.Id, $"type:{target.Type}", false, "critical"),
        };
        if (story is not null) sources.Add(new DirectorContextSourceDto("story_revision", story.Id, $"revision:{story.RevisionNumber}", true, "high"));
        sources.AddRange(characters.Select(item => new DirectorContextSourceDto("character", item.Id, $"updated:{item.UpdatedAt:O}", item.ContinuityLocks.Count > 0 || item.States.Any(state => state.ContinuityLocks.Count > 0), "relevant")));
        sources.AddRange(world.Entities.Select(item => new DirectorContextSourceDto(item.EntityType, item.Id, "current", item.IsLocked, "relevant")));
        sources.AddRange(world.Locks.Select(item => new DirectorContextSourceDto("world_lock", item.Id, "active", true, "critical")));
        if (production?.ProductionVersionId is Guid versionId) sources.Add(new DirectorContextSourceDto("production_version", versionId, production.Status ?? "current", true, "relevant"));
        if (production?.TakeId is Guid takeId) sources.Add(new DirectorContextSourceDto("take", takeId, production.TakeStatus ?? "current", true, "relevant"));
        sources.AddRange(collaboration.Reviews.Select(item => new DirectorContextSourceDto("review", item.Id, item.Status, item.IsFinal, "approval")));
        return sources;
    }

    private static DirectorGuideContext BuildLockedGuideContext(MovieGuideRevision revision, IReadOnlyList<MovieScene> scenes, IReadOnlyList<MovieShot> shots, bool hasCharacters, bool hasWorld)
    {
        var includeAudio = scenes.Any(scene => !string.IsNullOrWhiteSpace(scene.Narration) || !string.IsNullOrWhiteSpace(scene.Dialogue)) ||
            shots.Any(shot => !string.IsNullOrWhiteSpace(shot.Narration) || !string.IsNullOrWhiteSpace(shot.Dialogue) || HasAudioCue(shot.ProductionRequirements));
        var included = new HashSet<string>(StringComparer.Ordinal)
        {
            MovieGuideSectionTypes.StoryBible,
            MovieGuideSectionTypes.VisualBible,
            MovieGuideSectionTypes.CinematographyBible,
            MovieGuideSectionTypes.ContinuityBible,
        };
        if (hasCharacters) included.Add(MovieGuideSectionTypes.CharacterBibleReferences);
        if (hasWorld) included.Add(MovieGuideSectionTypes.WorldBibleReferences);
        if (includeAudio) included.Add(MovieGuideSectionTypes.AudioBible);
        var sections = MovieGuideSectionTypes.All.Where(included.Contains).Select(type => new DirectorGuideSectionContext(type, Bounded(GuideSection(revision, type), 50_000))).ToArray();
        return new DirectorGuideContext(
            GuideValue(revision.VisualBibleJson, "visualLanguage"),
            GuideValue(revision.CinematographyBibleJson, "cameraLanguage"),
            GuideValue(revision.VisualBibleJson, "colorAndLighting"),
            includeAudio ? GuideValue(revision.AudioBibleJson, "soundAndNarration") : string.Empty,
            GuideValue(revision.ContinuityBibleJson, "continuityRules"),
            revision.RevisionNumber,
            true,
            Bounded(revision.CinematographyBibleJson, 50_000),
            sections);
    }

    private static string GuideSection(MovieGuideRevision revision, string type) => type switch
    {
        MovieGuideSectionTypes.StoryBible => revision.StoryBibleJson,
        MovieGuideSectionTypes.CharacterBibleReferences => revision.CharacterBibleReferencesJson,
        MovieGuideSectionTypes.WorldBibleReferences => revision.WorldBibleReferencesJson,
        MovieGuideSectionTypes.VisualBible => revision.VisualBibleJson,
        MovieGuideSectionTypes.CinematographyBible => revision.CinematographyBibleJson,
        MovieGuideSectionTypes.AudioBible => revision.AudioBibleJson,
        MovieGuideSectionTypes.ContinuityBible => revision.ContinuityBibleJson,
        _ => "{}",
    };

    private static string GuideValue(string json, string propertyName)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return string.Empty;
            foreach (var property in document.RootElement.EnumerateObject())
                if (string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
                    return Bounded(property.Value.GetString(), 4_000);
        }
        catch (JsonException) { }
        return string.Empty;
    }

    private static bool HasAudioCue(string? value) => !string.IsNullOrWhiteSpace(value) &&
        (value.Contains("audio", StringComparison.OrdinalIgnoreCase) || value.Contains("sound", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("music", StringComparison.OrdinalIgnoreCase) || value.Contains("voice", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("dialogue", StringComparison.OrdinalIgnoreCase) || value.Contains("narration", StringComparison.OrdinalIgnoreCase));

    private static bool ContainsEstablishedName(string text, string? name)
    {
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(name)) return false;
        var start = 0;
        while (start < text.Length)
        {
            var index = text.IndexOf(name.Trim(), start, StringComparison.OrdinalIgnoreCase);
            if (index < 0) return false;
            var beforeIsWord = index > 0 && char.IsLetterOrDigit(text[index - 1]);
            var end = index + name.Trim().Length;
            var afterIsWord = end < text.Length && char.IsLetterOrDigit(text[end]);
            if (!beforeIsWord && !afterIsWord) return true;
            start = end;
        }
        return false;
    }

    private static DirectorShotContext ToShotContext(MovieShot shot) => new(shot.Id, shot.Sequence, Bounded(shot.Description, 8_000), Bounded(shot.CameraAndFraming, 2_000), Bounded(shot.CameraMotion, 2_000), shot.DurationSeconds, Bounded(shot.Narration, 8_000), Bounded(shot.Dialogue, 8_000), Bounded(shot.VisualContinuityNotes, 4_000), Bounded(shot.CinematographyJson, 20_000));
    private static string NormalizeTargetType(string? value) => string.IsNullOrWhiteSpace(value) ? DirectorContextTargetTypes.Project : value.Trim().ToLowerInvariant();
    private static string Bounded(string? value, int maxLength) => string.IsNullOrEmpty(value) || value.Length <= maxLength ? value ?? string.Empty : value[..maxLength];

    private sealed record DirectorResolvedTarget(string Type, Guid Id, Guid? StoryRevisionId, Guid? SceneId, Guid? ShotId, Guid? ProductionVersionId, Guid? TakeId);
}

public sealed class MovieDirectorService(
    TaslimDbContext db,
    MovieAuthorizationService authorization,
    MovieDirectorContextAssembler assembler,
    DirectorQualityPlanner qualityPlanner,
    MovieDirectorStoryAiService storyAiPlanner,
    MovieDirectorScenePlanningAiService scenePlanningAiPlanner,
    MovieShotPlanningContextAssembler shotPlanningContextAssembler,
    MovieShotPlanningAiService shotPlanningAiPlanner,
    IUsageLedgerService usageLedger,
    IEnumerable<IDirectorActionExecutor> executors) : IMovieDirectorService
{
    public async Task<DirectorProposalResponse?> CreateProposalAsync(Guid userId, Guid movieProjectId, DirectorProposalRequest request, CancellationToken cancellationToken = default)
    {
        var movie = await db.MovieProjects.AsNoTracking().Include(item => item.Guide).FirstOrDefaultAsync(item => item.Id == movieProjectId, cancellationToken);
        if (movie is null || !await authorization.CanAsync(userId, movieProjectId, MovieOperationalActions.DirectorProposalCreate, cancellationToken)) return null;
        if (request.PlanEditRepairAudio || !string.IsNullOrWhiteSpace(request.EditRepairAudioAction))
        {
            if (movie.Guide.LockedRevisionNumber is null) throw new DirectorValidationException("Lock the Movie Guide before creating an audio edit-repair proposal.");
            return await CreateEditRepairAudioProposalAsync(userId, movie, request, cancellationToken);
        }
        if (request.PlanScenes || DirectorScenePlanActionTypes.IsSupported(request.ScenePlanAction) || DirectorScenePlanActionTypes.IsSupported(request.ScenePlanningAction))
        {
            if (movie.Guide.LockedRevisionNumber is null) throw new DirectorValidationException("Lock the Movie Guide before creating a scene-plan proposal.");
            return await CreateScenePlanProposalAsync(userId, movie, request, cancellationToken);
        }
        if (!string.IsNullOrWhiteSpace(request.ShotPlanningAction))
        {
            if (movie.Guide.LockedRevisionNumber is null) throw new DirectorValidationException("Lock the Movie Guide before creating a shot-planning proposal.");
            return await CreateShotPlanningProposalAsync(userId, movie, request, cancellationToken);
        }
        if (!string.IsNullOrWhiteSpace(request.StoryAction))
        {
            if (movie.Guide.LockedRevisionNumber is null) throw new DirectorValidationException("Lock the Movie Guide before creating a Story Director proposal.");
            return await CreateStoryProposalAsync(userId, movie, request, cancellationToken);
        }
        var contextTarget = BuildContextTarget(request);
        var context = await assembler.AssembleAsync(userId, movieProjectId, contextTarget, cancellationToken);
        if (context is null) return null;
        var room = context.Context.RoomContext?.Room ?? DirectorRoomAwareness.NormalizeRoom(request.ContextRoom);
        if (room is DirectorRoomTypes.Scene or DirectorRoomTypes.Storyboard or DirectorRoomTypes.Production)
            return await CreateRoomPlanningProposalAsync(userId, movie, request, context, room, cancellationToken);
        var shot = request.ShotId.HasValue
            ? context.Context.Scenes.SelectMany(item => item.Shots).FirstOrDefault(item => item.Id == request.ShotId.Value)
            : context.Context.Scenes.SelectMany(item => item.Shots).FirstOrDefault();
        if (shot is null) throw new DirectorValidationException("Select a shot before creating a Director proposal.");
        if (request.BudgetLimitUsd is < 0) throw new DirectorValidationException("Budget limit cannot be negative.");

        var scene = context.Context.Scenes.First(item => item.Shots.Any(candidate => candidate.Id == shot.Id));
        var durationSeconds = shot.DurationSeconds ?? scene.DurationSeconds ?? Math.Min(movie.DurationSeconds, 60);
        if (!MovieDurationBudgetPolicy.IsSupportedSingleClipDuration(durationSeconds))
            throw new DirectorValidationException(MovieDurationBudgetPolicy.SingleClipDurationUnsupportedMessage);
        var recommendation = qualityPlanner.Recommend(new DirectorShotPlanningRequest(
            shot.Id, request.Importance, request.Complexity, request.BudgetSensitivity,
            durationSeconds, context.Context.Guide.ContinuityRules.Length > 0,
            request.RequestedQuality, request.BudgetLimitUsd));
        var rationale = recommendation.Reasons.ToArray();
        var now = DateTime.UtcNow;
        var directorContext = await GetOrCreateContextAsync(movie, context, cancellationToken);
        var proposal = new DirectorProposal
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProjectContextId = directorContext.Id,
            CreatedByUserId = userId, ContextVersion = directorContext.ContextVersion, ContextSnapshotHash = directorContext.SnapshotHash,
            Status = DirectorProposalStatuses.PendingApproval,
            Title = string.IsNullOrWhiteSpace(request.Goal) ? $"Plan shot {shot.Sequence}" : request.Goal.Trim(),
            Summary = $"Prepare shot {shot.Sequence} at {recommendation.QualityLevel} quality.",
            RationaleJson = JsonSerializer.Serialize(rationale), CreatedAt = now,
        };
        var action = new DirectorAction
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProposalId = proposal.Id,
            ActionType = DirectorActionTypes.GenerateShot, Status = DirectorActionStatuses.PendingApproval, ApprovalRequired = true,
            PayloadJson = JsonSerializer.Serialize(new DirectorGenerateShotPayload(shot.Id, recommendation.QualityLevel, durationSeconds, recommendation.EstimatedCostUsd)), CreatedAt = now,
        };
        proposal.Actions.Add(action);
        db.DirectorProposals.Add(proposal);
        db.DirectorDecisions.Add(new DirectorDecision
        {
            Id = Guid.NewGuid(), DirectorProjectContextId = directorContext.Id, MovieShotId = shot.Id, DecisionType = "quality_recommendation",
            QualityLevel = recommendation.QualityLevel, RationaleJson = JsonSerializer.Serialize(rationale), EstimatedCostUsd = recommendation.EstimatedCostUsd, CreatedAt = now,
        });
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ContextAssembled,
            SafeDetailsJson = JsonSerializer.Serialize(new { contextVersion = directorContext.ContextVersion, snapshotHash = context.SnapshotHash, contextTarget = context.Context.Target?.Type, assemblyMilliseconds = context.AssemblyMilliseconds }), CreatedAt = now,
        });
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ProposalCreated,
            SafeDetailsJson = JsonSerializer.Serialize(new { qualityLevel = recommendation.QualityLevel, estimatedCostUsd = recommendation.EstimatedCostUsd }), CreatedAt = now,
        });
        await db.SaveChangesAsync(cancellationToken);
        return new DirectorProposalResponse(ToDto(proposal, rationale, [new DirectorPlanItemDto(shot.Id, shot.Sequence, shot.Description, recommendation)]), context.Context with { ContextVersion = directorContext.ContextVersion });
    }

    private async Task<DirectorProposalResponse?> CreateEditRepairAudioProposalAsync(Guid userId, MovieProject movie, DirectorProposalRequest request, CancellationToken cancellationToken)
    {
        if (request.CanonicalTimeline is null)
            throw new DirectorValidationException("Provide the current canonical timeline before planning audio edit repair.");
        var action = DirectorEditRepairAudioActionTypes.Normalize(request.EditRepairAudioAction);
        if (string.IsNullOrWhiteSpace(action)) action = DirectorEditRepairAudioActionTypes.PlanAudioBridges;
        var plan = MovieDirectorEditRepairAudioPlanner.Plan(request.CanonicalTimeline, request.AudioCapabilities);
        MovieDirectorEditRepairAudioPlanner.ValidatePlan(plan);
        var serializedPayload = JsonSerializer.Serialize(new DirectorEditRepairAudioActionPayload(action, plan), DirectorJson.Options);
        if (serializedPayload.Length > 19_000)
            throw new DirectorValidationException("The audio edit-repair plan exceeds the bounded Director action payload.");

        var assembled = await assembler.AssembleAsync(userId, movie.Id, BuildContextTarget(request), cancellationToken);
        if (assembled is null) return null;
        var now = DateTime.UtcNow;
        var directorContext = await GetOrCreateContextAsync(movie, assembled, cancellationToken);
        var rationale = new List<string>
        {
            "canonical_timeline_version_checked",
            "existing_approved_audio_only",
            "bridge_ranges_are_advisory",
            "explicit_user_override_required",
        };
        if (plan.UnresolvedNeeds.Count > 0) rationale.Add("unresolved_audio_needs_present");
        var proposal = new DirectorProposal
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProjectContextId = directorContext.Id,
            CreatedByUserId = userId, ContextVersion = directorContext.ContextVersion, ContextSnapshotHash = directorContext.SnapshotHash,
            Status = DirectorProposalStatuses.PendingApproval,
            Title = string.IsNullOrWhiteSpace(request.Goal) ? "Repair audio bridges" : request.Goal.Trim(),
            Summary = $"Review {plan.Recommendations.Count} provider-free audio bridge recommendation(s) against canonical timeline v{plan.TimelineVersion}.",
            RationaleJson = JsonSerializer.Serialize(rationale), CreatedAt = now,
        };
        proposal.Actions.Add(new DirectorAction
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProposalId = proposal.Id,
            ActionType = DirectorActionTypes.EditRepairAudio, Status = DirectorActionStatuses.PendingApproval, ApprovalRequired = true,
            PayloadJson = serializedPayload, CreatedAt = now,
        });
        db.DirectorProposals.Add(proposal);
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ContextAssembled,
            SafeDetailsJson = JsonSerializer.Serialize(new { contextVersion = directorContext.ContextVersion, snapshotHash = request.CanonicalTimeline is null ? null : plan.CanonicalTimelineFingerprint, timelineVersion = plan.TimelineVersion, providerCalled = false }), CreatedAt = now,
        });
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ProposalCreated,
            SafeDetailsJson = JsonSerializer.Serialize(new { action, recommendationCount = plan.Recommendations.Count, unresolvedCount = plan.UnresolvedNeeds.Count, providerCalled = false, canonicalTimelineMutated = false }), CreatedAt = now,
        });
        await db.SaveChangesAsync(cancellationToken);
        var review = new DirectorEditRepairAudioReviewDto(action, plan.TimelineId, plan.TimelineVersion, plan.CanonicalTimelineFingerprint, plan.Recommendations, plan.UnresolvedNeeds, plan.RequiresUserOverride, false, false);
        return new DirectorProposalResponse(ToDto(proposal, rationale, [], editRepairAudio: review), assembled.Context with { ContextVersion = directorContext.ContextVersion });
    }

    private async Task<DirectorProposalResponse?> CreateScenePlanProposalAsync(Guid userId, MovieProject movie, DirectorProposalRequest request, CancellationToken cancellationToken)
    {
        var assembled = await assembler.AssembleAsync(userId, movie.Id, BuildContextTarget(request), cancellationToken);
        var storyContext = await assembler.AssembleStoryAsync(movie.Id, null, null, cancellationToken);
        if (assembled is null || storyContext is null) return null;
        if (storyContext.Value.Context.CurrentRevision is null && storyContext.Value.Context.ApprovedRevision is null)
            throw new DirectorValidationException("Create a current or approved Movie Story before creating a scene-plan proposal.");
        var generation = await scenePlanningAiPlanner.BuildAsync(request, storyContext.Value.Context, storyContext.Value.SnapshotHash, cancellationToken);
        var now = DateTime.UtcNow;
        var directorContext = await GetOrCreateContextAsync(movie, assembled, cancellationToken);
        var proposal = new DirectorProposal
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProjectContextId = directorContext.Id,
            CreatedByUserId = userId, ContextVersion = directorContext.ContextVersion, ContextSnapshotHash = directorContext.SnapshotHash,
            Status = DirectorProposalStatuses.PendingApproval, Title = generation.Title, Summary = generation.Summary,
            RationaleJson = JsonSerializer.Serialize(generation.Rationale), CreatedAt = now,
        };
        proposal.Actions.Add(new DirectorAction
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProposalId = proposal.Id,
            ActionType = DirectorActionTypes.ScenePlanning, Status = DirectorActionStatuses.PendingApproval, ApprovalRequired = true,
            PayloadJson = JsonSerializer.Serialize(generation.Payload, DirectorJson.Options), CreatedAt = now,
        });
        db.DirectorProposals.Add(proposal);
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent { Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ContextAssembled, SafeDetailsJson = JsonSerializer.Serialize(new { contextVersion = directorContext.ContextVersion, snapshotHash = storyContext.Value.SnapshotHash }), CreatedAt = now });
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent { Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ProposalCreated, SafeDetailsJson = JsonSerializer.Serialize(new { action = generation.Payload.Action, sceneCount = generation.Payload.Scenes.Count, targetDurationSeconds = generation.Payload.TargetDurationSeconds, qualityLevel = generation.Payload.QualityLevel }), CreatedAt = now });
        await db.SaveChangesAsync(cancellationToken);
        return new DirectorProposalResponse(ToDto(proposal, generation.Rationale, [], null, generation.Review), assembled.Context, storyContext.Value.Context);
    }

    private async Task<DirectorProposalResponse?> CreateShotPlanningProposalAsync(Guid userId, MovieProject movie, DirectorProposalRequest request, CancellationToken cancellationToken)
    {
        var sceneId = request.TargetSceneId ?? (string.Equals(request.ContextTargetType, DirectorContextTargetTypes.Scene, StringComparison.OrdinalIgnoreCase) ? request.ContextTargetId : null);
        if (!sceneId.HasValue) throw new DirectorValidationException("Select a Movie scene before creating a shot-planning proposal.");
        var context = await shotPlanningContextAssembler.AssembleAsync(userId, movie.Id, sceneId.Value, cancellationToken);
        if (context is null) return null;
        var generation = await shotPlanningAiPlanner.BuildAsync(request, context, cancellationToken);
        var actionType = MovieShotPlanningAiService.NormalizeAction(request.ShotPlanningAction);
        var now = DateTime.UtcNow;
        var directorSnapshotJson = JsonSerializer.Serialize(context.DirectorContext, DirectorJson.Options);
        var directorSnapshotHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(directorSnapshotJson))).ToLowerInvariant();
        var directorContext = await GetOrCreateContextAsync(movie, new DirectorContextAssemblyResult(context.DirectorContext, directorSnapshotJson, directorSnapshotHash), cancellationToken);
        var proposal = new DirectorProposal
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProjectContextId = directorContext.Id,
            CreatedByUserId = userId, ContextVersion = directorContext.ContextVersion, ContextSnapshotHash = directorContext.SnapshotHash,
            Status = DirectorProposalStatuses.PendingApproval,
            Title = string.IsNullOrWhiteSpace(request.Goal) ? $"{actionType} for {context.SelectedScene.Title}" : request.Goal.Trim(),
            Summary = generation.Summary, RationaleJson = JsonSerializer.Serialize(generation.Rationale), CreatedAt = now,
        };
        var payload = new DirectorShotPlanningPayload(context.SelectedScene.Id, context.SnapshotHash, context.SelectedScene.DurationSeconds, context.DirectorContext.DurationSeconds, context.ExistingActiveDurationSeconds, string.Equals(actionType, DirectorShotPlanningActionTypes.RegenerateShots, StringComparison.OrdinalIgnoreCase), generation.Routing.QualityLevel, generation.Shots);
        proposal.Actions.Add(new DirectorAction { Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProposalId = proposal.Id, ActionType = actionType, Status = DirectorActionStatuses.PendingApproval, ApprovalRequired = true, PayloadJson = JsonSerializer.Serialize(payload, DirectorJson.Options), CreatedAt = now });
        db.DirectorProposals.Add(proposal);
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent { Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ContextAssembled, SafeDetailsJson = JsonSerializer.Serialize(new { contextVersion = directorContext.ContextVersion, snapshotHash = context.SnapshotHash, sceneId = context.SelectedScene.Id }), CreatedAt = now });
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent { Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ProposalCreated, SafeDetailsJson = JsonSerializer.Serialize(new { action = actionType, shotCount = generation.Shots.Count }), CreatedAt = now });
        await db.SaveChangesAsync(cancellationToken);
        var review = new DirectorShotPlanReviewDto(context.SelectedScene.Id, context.SelectedScene.Title, context.SnapshotHash, context.SelectedScene.DurationSeconds, context.ExistingActiveDurationSeconds, generation.Shots.Sum(item => item.EstimatedDurationSeconds), true, payload.IsRegeneration);
        return new DirectorProposalResponse(ToDto(proposal, generation.Rationale, [], null, null, generation.Shots, review), context.DirectorContext with { ContextVersion = directorContext.ContextVersion });
    }

    public async Task<DirectorProposalResponse?> GetProposalAsync(Guid userId, Guid proposalId, CancellationToken cancellationToken = default)
    {
        var proposal = await QueryProposal().FirstOrDefaultAsync(item => item.Id == proposalId, cancellationToken);
        if (proposal is null || proposal.MovieProject.WorkspaceId != proposal.WorkspaceId || !await authorization.CanPermissionAsync(userId, proposal.MovieProjectId, MoviePermissions.View, cancellationToken)) return null;
        var target = await db.DirectorProjectContexts.AsNoTracking().FirstOrDefaultAsync(item => item.Id == proposal.DirectorProjectContextId && item.MovieProjectId == proposal.MovieProjectId && item.WorkspaceId == proposal.WorkspaceId, cancellationToken);
        var roomAction = proposal.Actions.FirstOrDefault(item => DirectorActionTypes.RoomPlanning.Contains(item.ActionType));
        var roomPayload = roomAction is null ? null : ReadRoomPayload(roomAction);
        var storyAction = proposal.Actions.FirstOrDefault(item => item.ActionType == DirectorActionTypes.StoryAssistance);
        var storyPayload = storyAction is null ? null : ReadStoryPayload(storyAction);
        var contextRoom = roomPayload?.Room ?? storyPayload?.ContextRoom ?? (roomAction is null ? null : RoomForPlanningAction(roomAction.ActionType));
        var context = target is null ? null : await assembler.AssembleAsync(userId, proposal.MovieProjectId, new DirectorContextTargetRequest
        {
            TargetType = target.TargetType,
            TargetId = target.TargetId,
            Room = contextRoom,
            SelectedSceneId = roomPayload?.SceneId,
            SelectedShotId = roomPayload?.ShotId,
        }, cancellationToken);
        if (context is null) return null;
        var storyContext = storyPayload is null ? null : await assembler.AssembleStoryAsync(proposal.MovieProjectId, storyPayload.TargetSceneId, storyPayload.TargetElementId, cancellationToken);
        return new DirectorProposalResponse(ToDto(proposal), context.Context with { ContextVersion = target!.ContextVersion }, storyContext?.Context);
    }

    public async Task<IReadOnlyList<DirectorHistoryDto>?> GetHistoryAsync(Guid userId, Guid movieProjectId, CancellationToken cancellationToken = default)
    {
        var movie = await db.MovieProjects.AsNoTracking().FirstOrDefaultAsync(item => item.Id == movieProjectId, cancellationToken);
        if (movie is null || !await authorization.CanPermissionAsync(userId, movieProjectId, MoviePermissions.View, cancellationToken)) return null;
        return await db.DirectorHistoryEvents.AsNoTracking().Where(item => item.WorkspaceId == movie.WorkspaceId && item.Proposal != null && item.Proposal.MovieProjectId == movieProjectId)
            .OrderByDescending(item => item.CreatedAt).Take(200).Select(item => new DirectorHistoryDto(item.Id, item.EventType, item.SafeDetailsJson, item.CreatedAt)).ToListAsync(cancellationToken);
    }

    public async Task<DirectorProposalDto?> ApproveProposalAsync(Guid userId, Guid proposalId, CancellationToken cancellationToken = default) => await SetProposalStatusAsync(userId, proposalId, true, cancellationToken);
    public async Task<DirectorProposalDto?> RejectProposalAsync(Guid userId, Guid proposalId, CancellationToken cancellationToken = default) => await SetProposalStatusAsync(userId, proposalId, false, cancellationToken);

    public async Task<DirectorActionExecutionResponse?> ExecuteActionAsync(Guid userId, Guid actionId, CancellationToken cancellationToken = default)
    {
        var action = await db.DirectorActions.Include(item => item.Proposal).Include(item => item.Results).FirstOrDefaultAsync(item => item.Id == actionId, cancellationToken);
        if (action is null || !await authorization.CanAsync(userId, action.MovieProjectId, MovieOperationalActions.DirectorProposalExecution, cancellationToken)) return null;
        EnsureActionIntegrity(action);
        if (action.Status == DirectorActionStatuses.Running)
        {
            if (await TryRecoverStaleRunningActionAsync(db, action.Id, DateTime.UtcNow, cancellationToken))
                throw new DirectorActionExecutionException(InterruptedFailureCode, "The previous run of this Director action was interrupted before it could finish. Review the Director history and create a new proposal to try again.");
            throw new DirectorActionExecutionException("DIRECTOR_ACTION_ALREADY_RUNNING", "This Director action is already running or has already completed.");
        }
        if (action.Status != DirectorActionStatuses.Ready || action.Proposal.Status != DirectorProposalStatuses.Approved) throw new DirectorActionNotApprovedException();
        var executor = executors.FirstOrDefault(item => string.Equals(item.ActionType, action.ActionType, StringComparison.OrdinalIgnoreCase));
        var startedAt = DateTime.UtcNow;
        var claim = await TryClaimCurrentReadyActionAsync(userId, action, executor is not null, startedAt, cancellationToken);
        if (claim.Outcome == DirectorActionClaimOutcome.Unauthorized) return null;
        if (claim.Outcome == DirectorActionClaimOutcome.AlreadyClaimed)
            throw new DirectorActionExecutionException("DIRECTOR_ACTION_ALREADY_RUNNING", "This Director action is already running or has already completed.");
        if (claim.Outcome == DirectorActionClaimOutcome.Stale)
        {
            if (claim.StaleResult is not null)
                return new DirectorActionExecutionResponse(ToDto(action), ToDto(claim.StaleResult));
            throw new DirectorProposalStaleException();
        }
        if (claim.Outcome == DirectorActionClaimOutcome.Unsupported)
            throw new DirectorActionExecutionException("DIRECTOR_ACTION_UNSUPPORTED", "This Director action is not available.");
        if (executor is null)
            throw new DirectorActionExecutionException("DIRECTOR_ACTION_UNSUPPORTED", "This Director action is not available.");

        DirectorActionExecution execution;
        try { execution = await executor.ExecuteAsync(action, userId, cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { execution = new(false, "DIRECTOR_ACTION_FAILED", "The Director action could not be completed.", null); }
        var result = new DirectorActionResult
        {
            Id = Guid.NewGuid(), DirectorActionId = action.Id,
            Status = execution.Succeeded ? DirectorActionStatuses.Succeeded : DirectorActionStatuses.Failed,
            SafeMessage = execution.SafeMessage, ResultJson = execution.ResultJson, CreatedAt = DateTime.UtcNow,
        };
        if (!await TrySettleDirectorActionAsync(db, action, DirectorActionStatuses.Running, result, execution.FailureCode, cancellationToken))
            throw new DirectorActionExecutionException("DIRECTOR_ACTION_ALREADY_RUNNING", "The execution claim for this Director action is no longer current.");
        return new DirectorActionExecutionResponse(ToDto(action), ToDto(result));
    }

    internal static async Task<bool> TrySettleDirectorActionAsync(
        TaslimDbContext db, DirectorAction action, string expectedStatus, DirectorActionResult result,
        string? failureCode, CancellationToken cancellationToken, bool expireProposal = false)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await TrySettleDirectorActionInTransactionAsync(db, action, expectedStatus, result, failureCode, cancellationToken, expireProposal))
            return false;
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static async Task<bool> TrySettleDirectorActionInTransactionAsync(
        TaslimDbContext db, DirectorAction action, string expectedStatus, DirectorActionResult result,
        string? failureCode, CancellationToken cancellationToken, bool expireProposal)
    {
        // Serialize stale decisions on the proposal before touching its individual actions.
        var expiryEvent = expireProposal
            ? await MarkProposalExpiredAsync(db, action.Proposal, result.CreatedAt, cancellationToken, action.Id)
            : null;
        if (expireProposal && expiryEvent is null) return false;
        var affected = await db.DirectorActions
            .Where(item => item.Id == action.Id && item.Status == expectedStatus
                && (expireProposal || expectedStatus != DirectorActionStatuses.Ready || item.Proposal.Status == DirectorProposalStatuses.Approved)
                && (expectedStatus != DirectorActionStatuses.Running || item.StartedAt == action.StartedAt))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, result.Status)
                .SetProperty(item => item.FailureCode, failureCode)
                .SetProperty(item => item.CompletedAt, result.CreatedAt), cancellationToken);
        if (affected != 1) return false;

        if (expiryEvent is not null) db.DirectorHistoryEvents.Add(expiryEvent);
        await db.Entry(action).ReloadAsync(cancellationToken);
        db.DirectorActionResults.Add(result);
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent
        {
            Id = Guid.NewGuid(), WorkspaceId = action.WorkspaceId, DirectorActionId = action.Id, DirectorProposalId = action.DirectorProposalId,
            EventType = result.Status == DirectorActionStatuses.Succeeded ? DirectorHistoryEventTypes.ActionSucceeded : DirectorHistoryEventTypes.ActionFailed,
            SafeDetailsJson = JsonSerializer.Serialize(new { FailureCode = failureCode }), CreatedAt = result.CreatedAt,
        });
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    internal static async Task<bool> TryClaimReadyActionAsync(
        TaslimDbContext db,
        Guid actionId,
        DateTime startedAt,
        CancellationToken cancellationToken,
        int? expectedContextVersion = null,
        string? expectedContextSnapshotHash = null)
    {
        var query = db.DirectorActions
            .Where(item => item.Id == actionId
                && item.Status == DirectorActionStatuses.Ready
                && item.Proposal.Status == DirectorProposalStatuses.Approved);
        if (expectedContextVersion.HasValue && expectedContextSnapshotHash is not null)
        {
            query = query.Where(item => item.Proposal.ContextVersion == expectedContextVersion.Value
                && item.Proposal.ContextSnapshotHash == expectedContextSnapshotHash
                && item.Proposal.Context.ContextVersion == expectedContextVersion.Value
                && item.Proposal.Context.SnapshotHash == expectedContextSnapshotHash);
        }

        var affected = await query
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, DirectorActionStatuses.Running)
                .SetProperty(item => item.StartedAt, startedAt), cancellationToken);
        return affected == 1;
    }

    private async Task<DirectorActionClaimAttempt> TryClaimCurrentReadyActionAsync(
        Guid userId, DirectorAction action, bool executorAvailable, DateTime startedAt, CancellationToken cancellationToken)
    {
        const int maxSerializationAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

                // Authorization and proposal freshness are deliberately read again inside the
                // same serializable transaction as the Ready->Running CAS. The earlier route
                // authorization only preserves the existing not-found behavior for denied users.
                DetachTrackedProjectAuthorization(userId, action.MovieProjectId);
                if (!await authorization.CanAsync(userId, action.MovieProjectId, MovieOperationalActions.DirectorProposalExecution, cancellationToken))
                    return new DirectorActionClaimAttempt(DirectorActionClaimOutcome.Unauthorized);

                var proposal = await db.DirectorProposals.AsNoTracking()
                    .FirstOrDefaultAsync(item => item.Id == action.DirectorProposalId
                        && item.MovieProjectId == action.MovieProjectId && item.WorkspaceId == action.WorkspaceId, cancellationToken);
                if (proposal is null || proposal.Status != DirectorProposalStatuses.Approved)
                    return new DirectorActionClaimAttempt(DirectorActionClaimOutcome.AlreadyClaimed);

                if (!await IsProposalCurrentAsync(proposal, userId, cancellationToken))
                {
                    var failureCode = StaleFailureCode(action.ActionType);
                    if (failureCode is null)
                    {
                        var expiryEvent = await MarkProposalExpiredAsync(db, action.Proposal, DateTime.UtcNow, cancellationToken);
                        if (expiryEvent is null) return new DirectorActionClaimAttempt(DirectorActionClaimOutcome.AlreadyClaimed);
                        db.DirectorHistoryEvents.Add(expiryEvent);
                        await db.SaveChangesAsync(cancellationToken);
                        await transaction.CommitAsync(cancellationToken);
                        return new DirectorActionClaimAttempt(DirectorActionClaimOutcome.Stale);
                    }

                    var staleResult = new DirectorActionResult
                    {
                        Id = Guid.NewGuid(), DirectorActionId = action.Id, Status = DirectorActionStatuses.Failed,
                        SafeMessage = "The Director proposal is stale. Create a new proposal from the current movie planning context.", CreatedAt = DateTime.UtcNow,
                    };
                    if (!await TrySettleDirectorActionInTransactionAsync(db, action, DirectorActionStatuses.Ready,
                        staleResult, failureCode, cancellationToken, expireProposal: true))
                        return new DirectorActionClaimAttempt(DirectorActionClaimOutcome.AlreadyClaimed);
                    await transaction.CommitAsync(cancellationToken);
                    return new DirectorActionClaimAttempt(DirectorActionClaimOutcome.Stale, staleResult);
                }

                if (!executorAvailable)
                    return new DirectorActionClaimAttempt(DirectorActionClaimOutcome.Unsupported);

                if (!await TryClaimReadyActionAsync(db, action.Id, startedAt, cancellationToken,
                    proposal.ContextVersion, proposal.ContextSnapshotHash))
                    return new DirectorActionClaimAttempt(DirectorActionClaimOutcome.AlreadyClaimed);
                await db.Entry(action).ReloadAsync(cancellationToken);
                db.DirectorHistoryEvents.Add(new DirectorHistoryEvent
                {
                    Id = Guid.NewGuid(), WorkspaceId = action.WorkspaceId, DirectorActionId = action.Id,
                    DirectorProposalId = action.DirectorProposalId, EventType = DirectorHistoryEventTypes.ActionStarted,
                    CreatedAt = startedAt,
                });
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new DirectorActionClaimAttempt(DirectorActionClaimOutcome.Claimed);
            }
            catch (Exception exception) when (IsSerializationFailure(exception) && attempt < maxSerializationAttempts)
            {
                // A concurrent Movie edit or permission change can invalidate the snapshot
                // after validation. Retry from a new serializable snapshot so it is re-read
                // before any executor is invoked.
            }
        }
    }

    private void DetachTrackedProjectAuthorization(Guid userId, Guid movieProjectId)
    {
        var members = db.ChangeTracker.Entries<MovieTeamMember>()
            .Where(entry => entry.Entity.UserId == userId && entry.Entity.MovieProjectId == movieProjectId)
            .ToArray();
        if (members.Length == 0) return;

        var memberIds = members.Select(entry => entry.Entity.Id).ToHashSet();
        foreach (var permission in db.ChangeTracker.Entries<MovieTeamMemberPermission>()
            .Where(entry => memberIds.Contains(entry.Entity.MovieTeamMemberId)).ToArray())
            permission.State = EntityState.Detached;
        foreach (var member in members)
            member.State = EntityState.Detached;
    }

    private static string? StaleFailureCode(string actionType) => actionType switch
    {
        DirectorActionTypes.EditRepairAudio => "DIRECTOR_EDIT_REPAIR_AUDIO_STALE",
        DirectorShotPlanningActionTypes.ProposeShots or DirectorShotPlanningActionTypes.RegenerateShots => DirectorShotPlanningFailureCodes.Stale,
        DirectorActionTypes.ScenePlanning or DirectorActionTypes.ShotPlanning => "DIRECTOR_SCENE_PLAN_STALE",
        _ => null,
    };

    private static bool IsSerializationFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure }) return true;
        return false;
    }

    private enum DirectorActionClaimOutcome { Claimed, Stale, Unauthorized, AlreadyClaimed, Unsupported }

    private sealed record DirectorActionClaimAttempt(DirectorActionClaimOutcome Outcome, DirectorActionResult? StaleResult = null);

    /// <summary>
    /// A Running claim becomes eligible for recovery after this interval. A late executor must
    /// still own its claim to publish a terminal result.
    /// </summary>
    internal static readonly TimeSpan RunningActionGrace = TimeSpan.FromMinutes(15);

    /// <summary>Terminal failure code recorded when an orphaned Running claim is reconciled.</summary>
    internal const string InterruptedFailureCode = "DIRECTOR_ACTION_INTERRUPTED";

    /// <summary>
    /// Reconciles a Director action that a crashed or client-aborted request left permanently Running.
    /// Recovery is a single compare-and-set over the same stale-Running predicate, so only one caller
    /// can win the transition and concurrent recoveries cannot settle an action twice or duplicate its
    /// history. The action is driven to a terminal Failed state rather than back to Ready: the executor
    /// may already have reached a paid provider before the process died, so re-driving it automatically
    /// could charge twice. A retry therefore goes through a fresh proposal.
    /// </summary>
    /// <returns>True only when this call won the Running to Failed transition.</returns>
    internal static async Task<bool> TryRecoverStaleRunningActionAsync(
        TaslimDbContext db,
        Guid actionId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var cutoff = now - RunningActionGrace;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var affected = await db.DirectorActions
            .Where(item => item.Id == actionId
                && item.Status == DirectorActionStatuses.Running
                && (item.StartedAt == null || item.StartedAt <= cutoff))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(item => item.Status, DirectorActionStatuses.Failed)
                .SetProperty(item => item.FailureCode, InterruptedFailureCode)
                .SetProperty(item => item.CompletedAt, now), cancellationToken);
        if (affected != 1) return false;
        var settled = await db.DirectorActions.AsNoTracking().SingleAsync(item => item.Id == actionId, cancellationToken);
        db.DirectorActionResults.Add(new DirectorActionResult { Id = Guid.NewGuid(), DirectorActionId = settled.Id, Status = DirectorActionStatuses.Failed, SafeMessage = "The Director action was interrupted before it could finish. Create a new proposal to try again.", ResultJson = null, CreatedAt = now });
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent { Id = Guid.NewGuid(), WorkspaceId = settled.WorkspaceId, DirectorActionId = settled.Id, DirectorProposalId = settled.DirectorProposalId, EventType = DirectorHistoryEventTypes.ActionFailed, SafeDetailsJson = JsonSerializer.Serialize(new { FailureCode = InterruptedFailureCode }), CreatedAt = now });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<DirectorProposalDto?> SetProposalStatusAsync(Guid userId, Guid proposalId, bool approve, CancellationToken cancellationToken)
    {
        var proposal = await db.DirectorProposals.Include(item => item.Actions).Include(item => item.MovieProject).FirstOrDefaultAsync(item => item.Id == proposalId, cancellationToken);
        if (proposal is null || proposal.MovieProject.WorkspaceId != proposal.WorkspaceId || !await authorization.CanAsync(userId, proposal.MovieProjectId, MovieOperationalActions.DirectorProposalApproval, cancellationToken)) return null;
        if (proposal.Status != DirectorProposalStatuses.PendingApproval) throw new DirectorValidationException("This proposal is no longer awaiting approval.");
        if (approve && !proposal.Actions.Any(item => item.ActionType is DirectorActionTypes.ScenePlanning or DirectorActionTypes.ShotPlanning or DirectorShotPlanningActionTypes.ProposeShots or DirectorShotPlanningActionTypes.RegenerateShots)
            && !await IsProposalCurrentAsync(proposal, userId, cancellationToken))
        {
            await ExpireStaleProposalAsync(proposal, cancellationToken);
            throw new DirectorProposalStaleException();
        }
        var now = DateTime.UtcNow;
        var nextStatus = approve ? DirectorProposalStatuses.Approved : DirectorProposalStatuses.Rejected;
        DateTime? approvedAt = approve ? now : null;
        DateTime? rejectedAt = approve ? null : now;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var changed = await db.DirectorProposals
            .Where(item => item.Id == proposal.Id && item.Status == DirectorProposalStatuses.PendingApproval)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, nextStatus)
                .SetProperty(item => item.ApprovedAt, approvedAt).SetProperty(item => item.RejectedAt, rejectedAt), cancellationToken);
        if (changed != 1) throw new DirectorValidationException("This proposal is no longer awaiting approval.");
        var pending = db.DirectorActions.Where(item => item.DirectorProposalId == proposal.Id && item.Status == DirectorActionStatuses.PendingApproval);
        var pendingIds = await pending.Select(item => item.Id).ToListAsync(cancellationToken);
        var actionStatus = approve ? DirectorActionStatuses.Ready : DirectorActionStatuses.Cancelled;
        await pending.ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, actionStatus)
            .SetProperty(item => item.ApprovedAt, approvedAt), cancellationToken);
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent { Id = Guid.NewGuid(), WorkspaceId = proposal.WorkspaceId, DirectorProposalId = proposal.Id, EventType = approve ? DirectorHistoryEventTypes.ProposalApproved : DirectorHistoryEventTypes.ProposalRejected, CreatedAt = now });
        if (approve)
        {
            foreach (var actionId in pendingIds)
                db.DirectorHistoryEvents.Add(new DirectorHistoryEvent { Id = Guid.NewGuid(), WorkspaceId = proposal.WorkspaceId, DirectorProposalId = proposal.Id, DirectorActionId = actionId, EventType = DirectorHistoryEventTypes.ActionReady, CreatedAt = now });
        }
        await db.SaveChangesAsync(cancellationToken);
        var decided = await db.DirectorProposals.AsNoTracking().Include(item => item.Actions)
            .SingleAsync(item => item.Id == proposal.Id, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ToDto(decided);
    }

    private async Task<DirectorProposalResponse?> CreateStoryProposalAsync(Guid userId, MovieProject movie, DirectorProposalRequest request, CancellationToken cancellationToken)
    {
        var assembled = await assembler.AssembleAsync(userId, movie.Id, BuildContextTarget(request), cancellationToken);
        var storyContext = await assembler.AssembleStoryAsync(movie.Id, request.TargetSceneId, request.TargetElementId, cancellationToken);
        if (assembled is null || storyContext is null) return null;
        var generation = await storyAiPlanner.BuildAsync(request, storyContext.Value.Context, cancellationToken);
        var plan = generation.Plan;
        var storyPayload = plan.Payload with { ContextRoom = request.ContextRoom };
        var now = DateTime.UtcNow;
        var directorContext = await GetOrCreateContextAsync(movie, assembled, cancellationToken);
        var proposal = new DirectorProposal
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProjectContextId = directorContext.Id,
            CreatedByUserId = userId, ContextVersion = directorContext.ContextVersion, ContextSnapshotHash = directorContext.SnapshotHash,
            Status = DirectorProposalStatuses.PendingApproval, Title = plan.Title, Summary = plan.Summary,
            RationaleJson = JsonSerializer.Serialize(plan.Rationale), CreatedAt = now,
        };
        proposal.Actions.Add(new DirectorAction
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProposalId = proposal.Id,
            ActionType = DirectorActionTypes.StoryAssistance, Status = DirectorActionStatuses.PendingApproval, ApprovalRequired = true,
            PayloadJson = JsonSerializer.Serialize(storyPayload, DirectorJson.Options), CreatedAt = now,
        });
        db.DirectorProposals.Add(proposal);
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent { Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ContextAssembled, SafeDetailsJson = JsonSerializer.Serialize(new { contextVersion = storyContext.Value.Context.ContextVersion, snapshotHash = storyContext.Value.SnapshotHash }), CreatedAt = now });
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent { Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ProposalCreated, SafeDetailsJson = JsonSerializer.Serialize(new { action = plan.Payload.Action, appliesToStory = plan.Review.AppliesToStory, qualityLevel = plan.Payload.QualityLevel, estimatedCostUsd = plan.Payload.EstimatedCostUsd }), CreatedAt = now });
        await db.SaveChangesAsync(cancellationToken);
        if (generation.Usage is not null)
        {
            var transaction = await usageLedger.GetOrCreatePendingAsync(movie.WorkspaceId, userId, movie.ProjectId, null, $"director-story:{proposal.Id:N}", UsageFeature.Movie, cancellationToken, estimatedProviderCostUsd: generation.Usage.EstimatedCost, costEstimateJson: JsonSerializer.Serialize(new { qualityLevel = plan.Payload.QualityLevel, estimatedCostUsd = plan.Payload.EstimatedCostUsd }));
            await usageLedger.CompleteAsync(transaction, generation.Usage, cancellationToken);
        }
        return new DirectorProposalResponse(ToDto(proposal, plan.Rationale, [], plan.Review), assembled.Context, storyContext.Value.Context);
    }

    private async Task<DirectorProposalResponse> CreateRoomPlanningProposalAsync(Guid userId, MovieProject movie, DirectorProposalRequest request, DirectorContextAssemblyResult assembled, string room, CancellationToken cancellationToken)
    {
        var roomContext = assembled.Context.RoomContext!;
        var actionType = string.IsNullOrWhiteSpace(request.RoomAction) ? roomContext.ValidActions.FirstOrDefault() : request.RoomAction.Trim();
        if (string.IsNullOrWhiteSpace(actionType) || !roomContext.ValidActions.Contains(actionType, StringComparer.OrdinalIgnoreCase))
        {
            var missing = roomContext.AvailablePrerequisites.Where(item => !item.Satisfied).Select(item => item.Label).ToArray();
            throw new DirectorValidationException(missing.Length == 0
                ? "The selected room has no valid Director action for this target."
                : $"Complete these Director prerequisites first: {string.Join(", ", missing)}.");
        }

        var selectedSceneId = roomContext.SelectedSceneId;
        var selectedShotId = roomContext.SelectedShotId;
        var actionLabel = actionType.Replace('_', ' ');
        var now = DateTime.UtcNow;
        var directorContext = await GetOrCreateContextAsync(movie, assembled, cancellationToken);
        var proposal = new DirectorProposal
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProjectContextId = directorContext.Id,
            CreatedByUserId = userId, Status = DirectorProposalStatuses.PendingApproval,
            Title = string.IsNullOrWhiteSpace(request.Goal) ? $"{room} {actionLabel}" : request.Goal.Trim(),
            Summary = selectedShotId.HasValue
                ? $"Prepare {room.ToLowerInvariant()} context for shot {selectedShotId.Value.ToString()[..8]}."
                : selectedSceneId.HasValue
                    ? $"Prepare {room.ToLowerInvariant()} context for the selected scene."
                    : $"Prepare {room.ToLowerInvariant()} context for this movie.",
            RationaleJson = JsonSerializer.Serialize(roomContext.AvailablePrerequisites.Where(item => item.Satisfied).Select(item => item.Key).Concat([actionType]).ToArray()), CreatedAt = now,
        };
        proposal.Actions.Add(new DirectorAction
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, DirectorProposalId = proposal.Id,
            ActionType = actionType, Status = DirectorActionStatuses.PendingApproval, ApprovalRequired = true,
            PayloadJson = JsonSerializer.Serialize(new DirectorRoomActionPayload(room, actionType, selectedSceneId, selectedShotId), DirectorJson.Options), CreatedAt = now,
        });
        db.DirectorProposals.Add(proposal);
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ContextAssembled,
            SafeDetailsJson = JsonSerializer.Serialize(new { contextVersion = directorContext.ContextVersion, snapshotHash = assembled.SnapshotHash, room, actionType, target = assembled.Context.Target?.Type, assemblyMilliseconds = assembled.AssemblyMilliseconds }), CreatedAt = now,
        });
        db.DirectorHistoryEvents.Add(new DirectorHistoryEvent
        {
            Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, DirectorProposalId = proposal.Id, EventType = DirectorHistoryEventTypes.ProposalCreated,
            SafeDetailsJson = JsonSerializer.Serialize(new { room, actionType, providerCalled = false }), CreatedAt = now,
        });
        await db.SaveChangesAsync(cancellationToken);
        return new DirectorProposalResponse(ToDto(proposal), assembled.Context with { ContextVersion = directorContext.ContextVersion });
    }

    private static DirectorContextTargetRequest BuildContextTarget(DirectorProposalRequest request)
    {
        var selectedShotId = request.SelectedShotId ?? request.ShotId;
        var requestedTargetType = request.ContextTargetType?.Trim().ToLowerInvariant();
        var targetType = request.RoomAction?.Trim().ToLowerInvariant() == DirectorActionTypes.ScenePlanning
            ? DirectorContextTargetTypes.Scene
            : requestedTargetType
                ?? (selectedShotId.HasValue ? DirectorContextTargetTypes.Shot : request.SelectedSceneId.HasValue ? DirectorContextTargetTypes.Scene : DirectorContextTargetTypes.Project);
        var room = request.ContextRoom;
        if (!string.IsNullOrWhiteSpace(requestedTargetType) && !DirectorContextTargetTypes.Supported.Contains(targetType))
        {
            room ??= requestedTargetType;
            targetType = DirectorContextTargetTypes.Project;
        }
        return new DirectorContextTargetRequest
        {
            TargetType = targetType,
            TargetId = targetType == DirectorContextTargetTypes.Scene && request.SelectedSceneId.HasValue
                ? request.SelectedSceneId
                : request.ContextTargetId ?? selectedShotId ?? request.SelectedSceneId,
            Room = room,
            SelectedSceneId = request.SelectedSceneId,
            SelectedShotId = selectedShotId,
        };
    }

    private async Task<DirectorProjectContext> GetOrCreateContextAsync(MovieProject movie, DirectorContextAssemblyResult assembled, CancellationToken cancellationToken)
    {
        var target = assembled.Context.Target ?? new DirectorContextTargetDto(DirectorContextTargetTypes.Project, movie.Id, null, null, null, null, null);
        var existing = await db.DirectorProjectContexts.FirstOrDefaultAsync(item => item.MovieProjectId == movie.Id && item.WorkspaceId == movie.WorkspaceId && item.TargetType == target.Type && item.TargetId == target.Id, cancellationToken);
        if (existing is null)
        {
            existing = new DirectorProjectContext { Id = Guid.NewGuid(), WorkspaceId = movie.WorkspaceId, MovieProjectId = movie.Id, TargetType = target.Type, TargetId = target.Id, SnapshotJson = assembled.SnapshotJson, SnapshotHash = assembled.SnapshotHash, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            db.DirectorProjectContexts.Add(existing);
        }
        else if (!string.Equals(existing.SnapshotHash, assembled.SnapshotHash, StringComparison.Ordinal))
        {
            existing.ContextVersion++;
            existing.SnapshotJson = assembled.SnapshotJson;
            existing.SnapshotHash = assembled.SnapshotHash;
            existing.UpdatedAt = DateTime.UtcNow;
        }
        return existing;
    }

    private async Task<bool> IsProposalCurrentAsync(DirectorProposal proposal, Guid userId, CancellationToken cancellationToken)
    {
        if (proposal.ContextVersion <= 0 || string.IsNullOrWhiteSpace(proposal.ContextSnapshotHash)) return false;

        var context = await db.DirectorProjectContexts.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == proposal.DirectorProjectContextId && item.MovieProjectId == proposal.MovieProjectId && item.WorkspaceId == proposal.WorkspaceId, cancellationToken);
        if (context is null || context.ContextVersion != proposal.ContextVersion || !string.Equals(context.SnapshotHash, proposal.ContextSnapshotHash, StringComparison.Ordinal)) return false;

        var current = await assembler.AssembleAsync(userId, proposal.MovieProjectId, new DirectorContextTargetRequest { TargetType = context.TargetType, TargetId = context.TargetId }, cancellationToken);
        return current is not null && string.Equals(current.SnapshotHash, proposal.ContextSnapshotHash, StringComparison.Ordinal);
    }

    private async Task ExpireStaleProposalAsync(DirectorProposal proposal, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var expiryEvent = await MarkProposalExpiredAsync(db, proposal, DateTime.UtcNow, cancellationToken);
        if (expiryEvent is not null) db.DirectorHistoryEvents.Add(expiryEvent);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task<DirectorHistoryEvent?> MarkProposalExpiredAsync(TaslimDbContext db, DirectorProposal proposal, DateTime now, CancellationToken cancellationToken, Guid? preserveActionId = null)
    {
        var expired = await db.DirectorProposals
            .Where(item => item.Id == proposal.Id && (item.Status == DirectorProposalStatuses.PendingApproval || item.Status == DirectorProposalStatuses.Approved))
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, DirectorProposalStatuses.Expired)
                .SetProperty(item => item.RejectedAt, now), cancellationToken);
        if (expired == 0) return null;
        await db.DirectorActions.Where(item => item.DirectorProposalId == proposal.Id && item.Id != preserveActionId
                && (item.Status == DirectorActionStatuses.PendingApproval || item.Status == DirectorActionStatuses.Ready))
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Status, DirectorActionStatuses.Cancelled)
                .SetProperty(item => item.FailureCode, "DIRECTOR_PROPOSAL_STALE"), cancellationToken);
        return new DirectorHistoryEvent
        {
            Id = Guid.NewGuid(), WorkspaceId = proposal.WorkspaceId, DirectorProposalId = proposal.Id,
            EventType = DirectorHistoryEventTypes.ProposalExpired, SafeDetailsJson = JsonSerializer.Serialize(new { reason = "context_changed" }), CreatedAt = now,
        };
    }

    private static void EnsureActionIntegrity(DirectorAction action)
    {
        if (action.Proposal is null || action.DirectorProposalId == Guid.Empty || action.DirectorProposalId != action.Proposal.Id
            || action.WorkspaceId == Guid.Empty || action.WorkspaceId != action.Proposal.WorkspaceId
            || action.MovieProjectId == Guid.Empty || action.MovieProjectId != action.Proposal.MovieProjectId
            || action.Proposal.MovieProjectId == Guid.Empty || action.Proposal.WorkspaceId == Guid.Empty)
            throw new DirectorActionExecutionException("DIRECTOR_ACTION_TARGET_INVALID", "The Director action target is invalid.");
    }

    private IQueryable<DirectorProposal> QueryProposal() => db.DirectorProposals.AsNoTracking().Include(item => item.Actions).ThenInclude(item => item.Results).Include(item => item.MovieProject);

    private static DirectorProposalDto ToDto(DirectorProposal proposal, IReadOnlyList<string>? rationale = null, IReadOnlyList<DirectorPlanItemDto>? plan = null, DirectorStoryReviewDto? storyReview = null, DirectorScenePlanReviewDto? scenePlan = null, IReadOnlyList<DirectorShotProposalDto>? shotPlan = null, DirectorShotPlanReviewDto? shotPlanReview = null, DirectorEditRepairAudioReviewDto? editRepairAudio = null)
    {
        var actions = proposal.Actions.OrderBy(item => item.CreatedAt).ToArray();
        var shotAction = actions.FirstOrDefault(item => string.Equals(item.ActionType, DirectorShotPlanningActionTypes.ProposeShots, StringComparison.OrdinalIgnoreCase) || string.Equals(item.ActionType, DirectorShotPlanningActionTypes.RegenerateShots, StringComparison.OrdinalIgnoreCase));
        var payload = shotAction is null ? null : ReadShotPlanningPayload(shotAction);
        var resolvedShotPlan = shotPlan ?? payload?.Shots;
        var resolvedShotReview = shotPlanReview ?? (payload is null ? null : new DirectorShotPlanReviewDto(payload.MovieSceneId, string.Empty, payload.ContextHash, payload.SceneDurationSeconds, payload.ExistingActiveDurationSeconds, payload.Shots.Sum(item => item.EstimatedDurationSeconds), payload.SceneDurationSeconds is null || payload.ExistingActiveDurationSeconds + payload.Shots.Sum(item => item.EstimatedDurationSeconds) <= payload.SceneDurationSeconds, payload.IsRegeneration));
        var resolvedEditRepairAudio = editRepairAudio ?? actions.Select(ReadEditRepairAudioReview).FirstOrDefault(item => item is not null);
        return new(proposal.Id, proposal.MovieProjectId, proposal.Status, proposal.Title, proposal.Summary, rationale ?? ParseRationale(proposal.RationaleJson), plan ?? [], actions.Select(ToDto).ToArray(), proposal.CreatedAt, proposal.ApprovedAt, storyReview ?? actions.Select(ReadStoryReview).FirstOrDefault(item => item is not null), scenePlan ?? actions.Select(ReadScenePlanReview).FirstOrDefault(item => item is not null), resolvedShotPlan, resolvedShotReview, resolvedEditRepairAudio);
    }
    private static DirectorActionDto ToDto(DirectorAction action) => new(action.Id, action.DirectorProposalId, action.ActionType, action.Status, action.ApprovalRequired, action.FailureCode, action.CreatedAt, action.ApprovedAt, action.StartedAt, action.CompletedAt, action.Results.OrderBy(item => item.CreatedAt).Select(ToDto).ToArray());
    private static DirectorActionResultDto ToDto(DirectorActionResult result) => new(result.Id, result.Status, result.SafeMessage, result.ResultJson, result.CreatedAt);
    private static IReadOnlyList<string> ParseRationale(string json) { try { return JsonSerializer.Deserialize<string[]>(json) ?? []; } catch (JsonException) { return []; } }
    private static DirectorStoryActionPayload? ReadStoryPayload(DirectorAction action) { try { return JsonSerializer.Deserialize<DirectorStoryActionPayload>(action.PayloadJson, DirectorJson.Options); } catch (JsonException) { return null; } }
    private static DirectorShotPlanningPayload? ReadShotPlanningPayload(DirectorAction action) { try { return JsonSerializer.Deserialize<DirectorShotPlanningPayload>(action.PayloadJson, DirectorJson.Options); } catch (JsonException) { return null; } }
    private static DirectorRoomActionPayload? ReadRoomPayload(DirectorAction action) { try { return JsonSerializer.Deserialize<DirectorRoomActionPayload>(action.PayloadJson, DirectorJson.Options); } catch (JsonException) { return null; } }
    private static DirectorEditRepairAudioReviewDto? ReadEditRepairAudioReview(DirectorAction action)
    {
        if (!string.Equals(action.ActionType, DirectorActionTypes.EditRepairAudio, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var payload = JsonSerializer.Deserialize<DirectorEditRepairAudioActionPayload>(action.PayloadJson, DirectorJson.Options);
            return payload is null ? null : new DirectorEditRepairAudioReviewDto(payload.Action, payload.Plan.TimelineId, payload.Plan.TimelineVersion, payload.Plan.CanonicalTimelineFingerprint, payload.Plan.Recommendations, payload.Plan.UnresolvedNeeds, payload.Plan.RequiresUserOverride, false, false);
        }
        catch (JsonException) { return null; }
    }
    private static string? RoomForPlanningAction(string actionType) => actionType switch
    {
        DirectorActionTypes.ScenePlanning or DirectorActionTypes.ShotPlanning => DirectorRoomTypes.Scene,
        DirectorActionTypes.StoryboardPreparation => DirectorRoomTypes.Storyboard,
        DirectorActionTypes.ProductionReadiness => DirectorRoomTypes.Production,
        DirectorActionTypes.ProjectReadiness => DirectorRoomTypes.Overview,
        _ => null,
    };
    private static DirectorStoryReviewDto? ReadStoryReview(DirectorAction action)
    {
        if (!string.Equals(action.ActionType, DirectorActionTypes.StoryAssistance, StringComparison.OrdinalIgnoreCase)) return null;
        var payload = ReadStoryPayload(action);
        return payload is null ? null : new DirectorStoryReviewDto(payload.Action, payload.BaseRevisionId, payload.Changes, payload.Findings, !string.Equals(payload.Action, DirectorStoryActionTypes.IdentifyInconsistencies, StringComparison.OrdinalIgnoreCase));
    }
    private static DirectorScenePlanReviewDto? ReadScenePlanReview(DirectorAction action)
    {
        if (!string.Equals(action.ActionType, DirectorActionTypes.ScenePlanning, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var payload = JsonSerializer.Deserialize<DirectorScenePlanActionPayload>(action.PayloadJson, DirectorJson.Options);
            return payload is null ? null : new DirectorScenePlanReviewDto(payload.Action, payload.BaseRevisionId, payload.Language, payload.AspectRatio, payload.TargetDurationSeconds, payload.TotalEstimatedDurationSeconds, payload.QualityLevel, payload.Scenes, ["approved_or_current_story_and_screenplay", "locked_movie_guide", "bounded_cast_world_and_continuity", "target_runtime"]);
        }
        catch (JsonException) { return null; }
    }
}

public sealed class MovieDirectorActionExecutor(TaslimDbContext db, IMovieStudioService movies, IMovieVideoProvider provider, IGenerationCostEstimator costEstimator) : IDirectorActionExecutor
{
    public string ActionType => DirectorActionTypes.GenerateShot;
    public async Task<DirectorActionExecution> ExecuteAsync(DirectorAction action, Guid executingUserId, CancellationToken cancellationToken = default)
    {
        if (!provider.IsAvailable) return new(false, GenerationJobErrorCodes.MovieProviderUnavailable, "The movie generation capability is not available.", null);
        DirectorGenerateShotPayload? payload;
        try { payload = JsonSerializer.Deserialize<DirectorGenerateShotPayload>(action.PayloadJson, DirectorJson.Options); }
        catch (JsonException) { payload = null; }
        if (payload is null) return new(false, "DIRECTOR_ACTION_INVALID", "The Director action payload is invalid.", null);
        var shot = await db.MovieShots.AsNoTracking().Include(item => item.Scene).ThenInclude(item => item.MovieProject)
            .FirstOrDefaultAsync(item => item.Id == payload.ShotId && item.Scene.MovieProjectId == action.MovieProjectId && item.Scene.MovieProject.WorkspaceId == action.WorkspaceId, cancellationToken);
        if (shot is null) return new(false, "DIRECTOR_ACTION_TARGET_INVALID", "The Director shot target is invalid.", null);
        var duration = shot.DurationSeconds ?? shot.Scene.DurationSeconds ?? Math.Min(shot.Scene.MovieProject.DurationSeconds, 60);
        if (!MovieDurationBudgetPolicy.IsSupportedSingleClipDuration(duration))
            return new(
                false,
                MovieDurationBudgetPolicy.SingleClipDurationUnsupportedCode,
                MovieDurationBudgetPolicy.SingleClipDurationUnsupportedMessage,
                null);
        var estimate = costEstimator.Estimate(new GenerationCostEstimationRequest(provider.Key, VideoDurationSeconds: duration * QualityMultiplier(payload.QualityLevel)));
        var result = await movies.GenerateShotAsync(executingUserId, shot.Id, new MovieStudioGenerationRequest($"Director: {payload.QualityLevel}", estimate.AmountUsd, estimate), cancellationToken, action.IdempotencyKey ?? $"director:{action.Id:N}");
        return result is null
            ? new(false, "DIRECTOR_SHOT_NOT_FOUND", "The Director shot could not be found.", null)
            : new(true, null, "The Director queued the shot for generation.", JsonSerializer.Serialize(new { result.Job.Id, result.ClipId }));
    }

    private static decimal QualityMultiplier(string quality) => quality switch
    {
        DirectorQualityLevels.Studio => 1.5m,
        DirectorQualityLevels.Cinematic => 1.25m,
        DirectorQualityLevels.Standard => 1m,
        _ => 0.75m,
    };
}
