using FluentValidation;
using FluentValidation.Results;

namespace TxnWatch.Api.Cqrs;

/// <summary>
/// Runs every <see cref="IValidator{T}"/> registered for the query, then the inner handler. What MediatR's validation
/// pipeline behaviour does, as one class: invalid input throws <see cref="ValidationException"/> (the 400 comes from
/// <c>Errors/ValidationExceptionHandler</c>) and the inner handler never runs.
/// </summary>
public sealed class ValidatingQueryHandler<TQuery, TResult>(IQueryHandler<TQuery, TResult> inner, IEnumerable<IValidator<TQuery>> validators)
    : IQueryHandler<TQuery, TResult>
{
    /// <summary>The handler this decorator wraps (the registration test checks every endpoint gets a decorated one).</summary>
    public IQueryHandler<TQuery, TResult> Inner => inner;

    public async Task<TResult> HandleAsync(TQuery query, CancellationToken cancellationToken)
    {
        await Validation.ThrowIfInvalidAsync(query, validators, cancellationToken);
        return await inner.HandleAsync(query, cancellationToken);
    }
}

/// <summary>The same for commands: validate, then change state.</summary>
public sealed class ValidatingCommandHandler<TCommand, TResult>(ICommandHandler<TCommand, TResult> inner, IEnumerable<IValidator<TCommand>> validators)
    : ICommandHandler<TCommand, TResult>
{
    public ICommandHandler<TCommand, TResult> Inner => inner;

    public async Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken)
    {
        await Validation.ThrowIfInvalidAsync(command, validators, cancellationToken);
        return await inner.HandleAsync(command, cancellationToken);
    }
}

internal static class Validation
{
    /// <summary>
    /// Every validator runs, and every failure is reported at once: a client fixes all its fields in one round trip.
    /// No validators registered = nothing to check (GetAlert: the route's <c>{id:guid}</c> constraint already checked its one
    /// value, and an unknown id is a 404, not a 400).
    /// </summary>
    public static async Task ThrowIfInvalidAsync<T>(T message, IEnumerable<IValidator<T>> validators, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        var failures = new List<ValidationFailure>();
        foreach (var validator in validators)
        {
            var result = await validator.ValidateAsync(message, cancellationToken);
            failures.AddRange(result.Errors);
        }

        if (failures.Count > 0)
        {
            throw new ValidationException(failures);
        }
    }
}
