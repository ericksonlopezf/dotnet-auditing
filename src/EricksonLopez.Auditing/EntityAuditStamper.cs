// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing;

/// <summary>
/// Default implementation of <see cref="IEntityAuditStamper"/> providing decoupled, impersonation-aware entity audit stamping using <see cref="TimeProvider"/>.
/// </summary>
public sealed class EntityAuditStamper : IEntityAuditStamper
{
    private readonly IAuditActorProvider _actorProvider;
    private readonly TimeProvider _timeProvider;
    private readonly IAuditContextProvider? _contextProvider;
    private readonly AuditConfiguration? _configuration;

    /// <summary>
    /// Initializes a new instance of the <see cref="EntityAuditStamper"/> class.
    /// </summary>
    /// <param name="actorProvider">The provider used to resolve the active actor when no ambient scope override is present.</param>
    /// <param name="timeProvider">The optional deterministic <see cref="TimeProvider"/>. Defaults to <see cref="TimeProvider.System"/> when <see langword="null"/>.</param>
    /// <param name="contextProvider">The optional context provider used to resolve the active execution plane.</param>
    /// <param name="configuration">The optional audit configuration controlling actor attribution during impersonation.</param>
    /// <exception cref="ArgumentNullException"><paramref name="actorProvider"/> is <see langword="null"/>.</exception>
    public EntityAuditStamper(
        IAuditActorProvider actorProvider,
        TimeProvider? timeProvider = null,
        IAuditContextProvider? contextProvider = null,
        AuditConfiguration? configuration = null)
    {
        _actorProvider = actorProvider ?? throw new ArgumentNullException(nameof(actorProvider));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _contextProvider = contextProvider;
        _configuration = configuration;
    }

    /// <inheritdoc/>
    public AuditStamp CaptureStamp()
    {
        var timestamp = AmbientAuditTimeProvider.TryGetAmbientTime(out var ambientUtc)
            ? ambientUtc
            : _timeProvider.GetUtcNow();

        var scope = AuditScope.Current;
        var actor = scope?.EffectiveActor ?? _actorProvider.GetCurrentActor();
        var impersonation = scope?.EffectiveImpersonation;
        var plane = scope?.EffectiveExecutionPlane
            ?? _contextProvider?.GetCurrentContext()?.ExecutionPlane
            ?? AuditExecutionPlane.Unspecified;

        return new AuditStamp(
            ActorId: actor.Id,
            Timestamp: timestamp,
            ImpersonatorId: impersonation?.ImpersonatorId,
            ExecutionPlane: plane);
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/> is <see langword="null"/>.</exception>
    public AuditStamp AuditEntityForInsert(IAuditableTarget entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var stamp = CaptureStamp();
        entity.MarkCreated(ResolveEffectiveActorId(stamp), stamp.Timestamp);
        return stamp;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/> is <see langword="null"/>.</exception>
    public AuditStamp AuditEntityForUpdate(IAuditableTarget entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var stamp = CaptureStamp();
        entity.MarkUpdated(ResolveEffectiveActorId(stamp), stamp.Timestamp);
        return stamp;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/> is <see langword="null"/>.</exception>
    public AuditStamp AuditEntityForDelete(IAuditableTarget entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var stamp = CaptureStamp();
        entity.MarkDeleted(ResolveEffectiveActorId(stamp), stamp.Timestamp);
        return stamp;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/> or <paramref name="actorParser"/> is <see langword="null"/>.</exception>
    public AuditStamp AuditEntityForInsert<TActorId>(IAuditableTarget<TActorId> entity, Func<string, TActorId> actorParser)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(actorParser);

        var stamp = CaptureStamp();
        var typedActor = actorParser(ResolveEffectiveActorId(stamp));
        entity.MarkCreated(typedActor, stamp.Timestamp);
        return stamp;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/> or <paramref name="actorParser"/> is <see langword="null"/>.</exception>
    public AuditStamp AuditEntityForUpdate<TActorId>(IAuditableTarget<TActorId> entity, Func<string, TActorId> actorParser)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(actorParser);

        var stamp = CaptureStamp();
        var typedActor = actorParser(ResolveEffectiveActorId(stamp));
        entity.MarkUpdated(typedActor, stamp.Timestamp);
        return stamp;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/> or <paramref name="actorParser"/> is <see langword="null"/>.</exception>
    public AuditStamp AuditEntityForDelete<TActorId>(IAuditableTarget<TActorId> entity, Func<string, TActorId> actorParser)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(actorParser);

        var stamp = CaptureStamp();
        var typedActor = actorParser(ResolveEffectiveActorId(stamp));
        entity.MarkDeleted(typedActor, stamp.Timestamp);
        return stamp;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/>, <paramref name="actorParser"/>, or <paramref name="applyStamp"/> is <see langword="null"/>.</exception>
    public AuditStamp AuditEntityForInsert<TEntity, TActorId>(
        TEntity entity,
        Func<string, TActorId> actorParser,
        Action<TEntity, TActorId, DateTimeOffset> applyStamp)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(actorParser);
        ArgumentNullException.ThrowIfNull(applyStamp);

        var stamp = CaptureStamp();
        var typedActor = actorParser(ResolveEffectiveActorId(stamp));
        applyStamp(entity, typedActor, stamp.Timestamp);
        return stamp;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/>, <paramref name="actorParser"/>, or <paramref name="applyStamp"/> is <see langword="null"/>.</exception>
    public AuditStamp AuditEntityForUpdate<TEntity, TActorId>(
        TEntity entity,
        Func<string, TActorId> actorParser,
        Action<TEntity, TActorId, DateTimeOffset> applyStamp)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(actorParser);
        ArgumentNullException.ThrowIfNull(applyStamp);

        var stamp = CaptureStamp();
        var typedActor = actorParser(ResolveEffectiveActorId(stamp));
        applyStamp(entity, typedActor, stamp.Timestamp);
        return stamp;
    }

    /// <inheritdoc/>
    /// <exception cref="ArgumentNullException"><paramref name="entity"/>, <paramref name="actorParser"/>, or <paramref name="applyStamp"/> is <see langword="null"/>.</exception>
    public AuditStamp AuditEntityForDelete<TEntity, TActorId>(
        TEntity entity,
        Func<string, TActorId> actorParser,
        Action<TEntity, TActorId, DateTimeOffset> applyStamp)
        where TEntity : class
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(actorParser);
        ArgumentNullException.ThrowIfNull(applyStamp);

        var stamp = CaptureStamp();
        var typedActor = actorParser(ResolveEffectiveActorId(stamp));
        applyStamp(entity, typedActor, stamp.Timestamp);
        return stamp;
    }

    private string ResolveEffectiveActorId(AuditStamp stamp)
    {
        var mode = _configuration?.EntityActorResolution ?? EntityAuditActorResolution.EffectiveOperator;
        return mode == EntityAuditActorResolution.SubjectActor
            ? stamp.ActorId
            : stamp.EffectiveOperatorId;
    }
}
