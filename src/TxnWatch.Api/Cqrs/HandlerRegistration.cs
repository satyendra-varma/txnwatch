using FluentValidation;
using Microsoft.Extensions.Options;
using TxnWatch.Api.Alerts;
using TxnWatch.Persistence;

namespace TxnWatch.Api.Cqrs;

public static class HandlerRegistration
{
    /// <summary>
    /// Every handler and validator, registered by hand: no assembly scanning, no mediator.
    /// <para>
    /// How an endpoint gets its handler: DI keys a service by its full closed generic type. An endpoint parameter
    /// <c>[FromServices] ICommandHandler&lt;CloseAlert, CloseAlertResult&gt;</c> asks for exactly that type, and DI hands back
    /// the one registration for it. The generic type the compiler checks is the routing: no <c>Send()</c>, no reflection,
    /// and "go to definition" on the type lands here.
    /// </para>
    /// <para>
    /// How the decorator wraps it: each registration is a factory. It builds the real handler (<c>inner</c>), then returns
    /// <c>new ValidatingCommandHandler&lt;…&gt;(inner, validators)</c>, which implements the same interface. So the endpoint
    /// receives the decorator without knowing it: the decorator runs every <c>IValidator&lt;CloseAlert&gt;</c>, throws on a
    /// failure (→ 400), and only then calls the inner handler. Same lifetime as the DbContext (scoped: one per request).
    /// </para>
    /// <para>
    /// Adding a handler is one line here (and its validator one more). <c>[FromServices]</c> on endpoint parameters
    /// matters: without it, a forgotten line would make minimal APIs treat the parameter as a JSON body instead of
    /// failing. An integration test resolves every handler the endpoints use and checks it is the decorator.
    /// </para>
    /// </summary>
    public static IServiceCollection AddAlertHandlers(this IServiceCollection services)
    {
        // Validators hold no state: one instance each.
        services.AddSingleton<IValidator<ListAlerts>>(provider => new ListAlertsValidator(provider.GetRequiredService<IOptions<AlertsOptions>>()));
        services.AddSingleton<IValidator<CloseAlert>, CloseAlertValidator>();

        services.AddQueryHandler<ListAlerts, AlertPage>(provider =>
            new ListAlertsHandler(provider.GetRequiredService<TxnWatchDbContext>()));

        services.AddQueryHandler<GetAlert, AlertDetails?>(provider =>
            new GetAlertHandler(provider.GetRequiredService<TxnWatchDbContext>(), provider.GetRequiredService<IOptions<AlertsOptions>>()));

        services.AddCommandHandler<CloseAlert, CloseAlertResult>(provider =>
            new CloseAlertHandler(
                provider.GetRequiredService<TxnWatchDbContext>(),
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<CloseAlertHandler>>()));

        return services;
    }

    /// <summary>Registers <c>IQueryHandler&lt;TQuery, TResult&gt;</c> as the validating decorator around <paramref name="create"/>'s handler.</summary>
    private static void AddQueryHandler<TQuery, TResult>(this IServiceCollection services, Func<IServiceProvider, IQueryHandler<TQuery, TResult>> create) =>
        services.AddScoped<IQueryHandler<TQuery, TResult>>(provider =>
            new ValidatingQueryHandler<TQuery, TResult>(create(provider), provider.GetServices<IValidator<TQuery>>()));

    /// <summary>Registers <c>ICommandHandler&lt;TCommand, TResult&gt;</c> as the validating decorator around <paramref name="create"/>'s handler.</summary>
    private static void AddCommandHandler<TCommand, TResult>(this IServiceCollection services, Func<IServiceProvider, ICommandHandler<TCommand, TResult>> create) =>
        services.AddScoped<ICommandHandler<TCommand, TResult>>(provider =>
            new ValidatingCommandHandler<TCommand, TResult>(create(provider), provider.GetServices<IValidator<TCommand>>()));
}
