namespace TxnWatch.Api.Cqrs;

/// <summary>
/// Reads, changes nothing. One handler per query type, found by its closed generic type in DI (see
/// <see cref="HandlerRegistration"/>).
/// </summary>
public interface IQueryHandler<in TQuery, TResult>
{
    Task<TResult> HandleAsync(TQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// Changes state. Returns a result, not void: the expected outcomes (done, not found, already closed) are values the
/// endpoint maps to status codes. Invalid input is the caller's bug and throws.
/// </summary>
public interface ICommandHandler<in TCommand, TResult>
{
    Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken);
}
