using TxnWatch.Api.Alerts;
using TxnWatch.Persistence;

namespace TxnWatch.Api.Cqrs;

public static class HandlerRegistration
{
    /// <summary>
    /// Every handler, registered by hand: no assembly scanning, no mediator.
    /// <para>
    /// How an endpoint gets its handler: DI keys a service by its full closed generic type. An endpoint parameter
    /// <c>[FromServices] IQueryHandler&lt;ListAlerts, AlertPage&gt;</c> asks for exactly that type, and DI hands back the one
    /// registration for it. The generic type the compiler checks is the routing: no <c>Send()</c>, no reflection, and
    /// "go to definition" lands on the handler. Adding a handler is one line here. <c>[FromServices]</c> matters: without
    /// it, a forgotten line would make minimal APIs treat the parameter as a JSON body instead of failing.
    /// </para>
    /// </summary>
    public static IServiceCollection AddAlertHandlers(this IServiceCollection services)
    {
        services.AddScoped<IQueryHandler<ListAlerts, AlertPage>>(provider =>
            new ListAlertsHandler(provider.GetRequiredService<TxnWatchDbContext>()));

        return services;
    }
}
