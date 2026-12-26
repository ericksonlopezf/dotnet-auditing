// Copyright © Erickson Lopez. MIT License.
using System;

namespace EricksonLopez.Auditing;

/// <summary>
/// Defines a centralized, decoupled entity audit stamper (<c>AuditEntityForInsert</c>, <c>AuditEntityForUpdate</c>, <c>AuditEntityForDelete</c>)
/// driven by <see cref="TimeProvider"/> and impersonation-aware actor resolution for Unit of Work and repository implementations.
/// </summary>
public interface IEntityAuditStamper
{
    /// <summary>
    /// Captures the current deterministic <see cref="AuditStamp"/> from the active <see cref="TimeProvider"/>, ambient scope, and actor provider.
    /// </summary>
    /// <returns>An immutable <see cref="AuditStamp"/> representing the active actor, optional impersonator, plane, and UTC timestamp.</returns>
    AuditStamp CaptureStamp();

    /// <summary>
    /// Stamps creation metadata onto an <see cref="IAuditableTarget"/> entity immediately prior to SQL insert execution.
    /// </summary>
    /// <param name="entity">The entity to stamp for insertion.</param>
    /// <returns>The applied <see cref="AuditStamp"/>.</returns>
    AuditStamp AuditEntityForInsert(IAuditableTarget entity);

    /// <summary>
    /// Stamps modification metadata onto an <see cref="IAuditableTarget"/> entity immediately prior to SQL update execution.
    /// </summary>
    /// <param name="entity">The entity to stamp for update.</param>
    /// <returns>The applied <see cref="AuditStamp"/>.</returns>
    AuditStamp AuditEntityForUpdate(IAuditableTarget entity);

    /// <summary>
    /// Stamps soft-deletion metadata onto an <see cref="IAuditableTarget"/> entity immediately prior to SQL soft-delete execution.
    /// </summary>
    /// <param name="entity">The entity to stamp for soft-deletion.</param>
    /// <returns>The applied <see cref="AuditStamp"/>.</returns>
    AuditStamp AuditEntityForDelete(IAuditableTarget entity);

    /// <summary>
    /// Stamps creation metadata onto a strongly-typed <see cref="IAuditableTarget{TActorId}"/> entity.
    /// </summary>
    /// <typeparam name="TActorId">The strongly-typed actor identifier.</typeparam>
    /// <param name="entity">The entity to stamp for insertion.</param>
    /// <param name="actorParser">A deterministic conversion function mapping the resolved actor string to <typeparamref name="TActorId"/>.</param>
    /// <returns>The applied <see cref="AuditStamp"/>.</returns>
    AuditStamp AuditEntityForInsert<TActorId>(IAuditableTarget<TActorId> entity, Func<string, TActorId> actorParser);

    /// <summary>
    /// Stamps modification metadata onto a strongly-typed <see cref="IAuditableTarget{TActorId}"/> entity.
    /// </summary>
    /// <typeparam name="TActorId">The strongly-typed actor identifier.</typeparam>
    /// <param name="entity">The entity to stamp for update.</param>
    /// <param name="actorParser">A deterministic conversion function mapping the resolved actor string to <typeparamref name="TActorId"/>.</param>
    /// <returns>The applied <see cref="AuditStamp"/>.</returns>
    AuditStamp AuditEntityForUpdate<TActorId>(IAuditableTarget<TActorId> entity, Func<string, TActorId> actorParser);

    /// <summary>
    /// Stamps soft-deletion metadata onto a strongly-typed <see cref="IAuditableTarget{TActorId}"/> entity.
    /// </summary>
    /// <typeparam name="TActorId">The strongly-typed actor identifier.</typeparam>
    /// <param name="entity">The entity to stamp for soft-deletion.</param>
    /// <param name="actorParser">A deterministic conversion function mapping the resolved actor string to <typeparamref name="TActorId"/>.</param>
    /// <returns>The applied <see cref="AuditStamp"/>.</returns>
    AuditStamp AuditEntityForDelete<TActorId>(IAuditableTarget<TActorId> entity, Func<string, TActorId> actorParser);

    /// <summary>
    /// Stamps creation metadata onto an arbitrary pure-domain entity using an explicit zero-reflection callback.
    /// </summary>
    /// <typeparam name="TEntity">The pure domain entity type.</typeparam>
    /// <typeparam name="TActorId">The strongly-typed actor identifier type.</typeparam>
    /// <param name="entity">The pure domain entity instance.</param>
    /// <param name="actorParser">A deterministic conversion function mapping the resolved actor string to <typeparamref name="TActorId"/>.</param>
    /// <param name="applyStamp">The callback invoking the entity's creation audit method (for example, <c>(e, uid, ts) =&gt; e.MarkCreated(uid, ts)</c>).</param>
    /// <returns>The applied <see cref="AuditStamp"/>.</returns>
    AuditStamp AuditEntityForInsert<TEntity, TActorId>(
        TEntity entity,
        Func<string, TActorId> actorParser,
        Action<TEntity, TActorId, DateTimeOffset> applyStamp)
        where TEntity : class;

    /// <summary>
    /// Stamps modification metadata onto an arbitrary pure-domain entity using an explicit zero-reflection callback.
    /// </summary>
    /// <typeparam name="TEntity">The pure domain entity type.</typeparam>
    /// <typeparam name="TActorId">The strongly-typed actor identifier type.</typeparam>
    /// <param name="entity">The pure domain entity instance.</param>
    /// <param name="actorParser">A deterministic conversion function mapping the resolved actor string to <typeparamref name="TActorId"/>.</param>
    /// <param name="applyStamp">The callback invoking the entity's update audit method (for example, <c>(e, uid, ts) =&gt; e.MarkUpdated(uid, ts)</c>).</param>
    /// <returns>The applied <see cref="AuditStamp"/>.</returns>
    AuditStamp AuditEntityForUpdate<TEntity, TActorId>(
        TEntity entity,
        Func<string, TActorId> actorParser,
        Action<TEntity, TActorId, DateTimeOffset> applyStamp)
        where TEntity : class;

    /// <summary>
    /// Stamps soft-deletion metadata onto an arbitrary pure-domain entity using an explicit zero-reflection callback.
    /// </summary>
    /// <typeparam name="TEntity">The pure domain entity type.</typeparam>
    /// <typeparam name="TActorId">The strongly-typed actor identifier type.</typeparam>
    /// <param name="entity">The pure domain entity instance.</param>
    /// <param name="actorParser">A deterministic conversion function mapping the resolved actor string to <typeparamref name="TActorId"/>.</param>
    /// <param name="applyStamp">The callback invoking the entity's soft-delete audit method (for example, <c>(e, uid, ts) =&gt; e.MarkDeleted(uid, ts)</c>).</param>
    /// <returns>The applied <see cref="AuditStamp"/>.</returns>
    AuditStamp AuditEntityForDelete<TEntity, TActorId>(
        TEntity entity,
        Func<string, TActorId> actorParser,
        Action<TEntity, TActorId, DateTimeOffset> applyStamp)
        where TEntity : class;
}
