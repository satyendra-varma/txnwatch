using FluentValidation;
using TxnWatch.Api.Cqrs;

namespace TxnWatch.UnitTests.Api;

/// <summary>
/// The two decorators (what MediatR's validation pipeline behaviour would be): every validator runs, every failure is
/// reported at once, and the inner handler runs only when nothing failed.
/// </summary>
public class ValidatingHandlersTests
{
    private sealed record Message(string? Text, int Number);

    private sealed class TextValidator : AbstractValidator<Message>
    {
        public TextValidator() => RuleFor(m => m.Text).NotEmpty().WithMessage("Text is required.");
    }

    private sealed class NumberValidator : AbstractValidator<Message>
    {
        public NumberValidator() => RuleFor(m => m.Number).GreaterThan(0).WithMessage("Number must be positive.");
    }

    private sealed class RecordingQueryHandler : IQueryHandler<Message, string>
    {
        public int Calls { get; private set; }

        public Task<string> HandleAsync(Message query, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult("answer");
        }
    }

    private sealed class RecordingCommandHandler : ICommandHandler<Message, string>
    {
        public int Calls { get; private set; }

        public Task<string> HandleAsync(Message command, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult("done");
        }
    }

    private static readonly IValidator<Message>[] Both = [new TextValidator(), new NumberValidator()];

    [Fact]
    public async Task Query_Invalid_ThrowsWithEveryFailureFromEveryValidator_AndDoesNotCallTheInnerHandler()
    {
        var inner = new RecordingQueryHandler();
        var decorator = new ValidatingQueryHandler<Message, string>(inner, Both);

        var ex = await Assert.ThrowsAsync<ValidationException>(() => decorator.HandleAsync(new Message("", 0), TestContext.Current.CancellationToken));

        Assert.Equal(["Number", "Text"], ex.Errors.Select(e => e.PropertyName).Order());
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public async Task Query_OneValidatorFailing_StillThrows()
    {
        var inner = new RecordingQueryHandler();
        var decorator = new ValidatingQueryHandler<Message, string>(inner, Both);

        var ex = await Assert.ThrowsAsync<ValidationException>(() => decorator.HandleAsync(new Message("ok", 0), TestContext.Current.CancellationToken));

        Assert.Equal("Number", Assert.Single(ex.Errors).PropertyName);
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public async Task Query_Valid_CallsTheInnerHandlerOnce_AndReturnsItsResult()
    {
        var inner = new RecordingQueryHandler();
        var decorator = new ValidatingQueryHandler<Message, string>(inner, Both);

        var result = await decorator.HandleAsync(new Message("ok", 1), TestContext.Current.CancellationToken);

        Assert.Equal("answer", result);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Query_WithoutValidators_CallsTheInnerHandler()
    {
        var inner = new RecordingQueryHandler();
        var decorator = new ValidatingQueryHandler<Message, string>(inner, []);

        await decorator.HandleAsync(new Message(null, -1), TestContext.Current.CancellationToken);

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public void Query_ExposesTheInnerHandler()
    {
        var inner = new RecordingQueryHandler();

        Assert.Same(inner, new ValidatingQueryHandler<Message, string>(inner, Both).Inner);
    }

    [Fact]
    public async Task Command_Invalid_ThrowsWithEveryFailureFromEveryValidator_AndDoesNotCallTheInnerHandler()
    {
        var inner = new RecordingCommandHandler();
        var decorator = new ValidatingCommandHandler<Message, string>(inner, Both);

        var ex = await Assert.ThrowsAsync<ValidationException>(() => decorator.HandleAsync(new Message(null, 0), TestContext.Current.CancellationToken));

        Assert.Equal(["Number", "Text"], ex.Errors.Select(e => e.PropertyName).Order());
        Assert.Equal(0, inner.Calls);
    }

    [Fact]
    public async Task Command_Valid_CallsTheInnerHandlerOnce_AndReturnsItsResult()
    {
        var inner = new RecordingCommandHandler();
        var decorator = new ValidatingCommandHandler<Message, string>(inner, Both);

        var result = await decorator.HandleAsync(new Message("ok", 7), TestContext.Current.CancellationToken);

        Assert.Equal("done", result);
        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task Command_WithoutValidators_CallsTheInnerHandler()
    {
        var inner = new RecordingCommandHandler();
        var decorator = new ValidatingCommandHandler<Message, string>(inner, []);

        await decorator.HandleAsync(new Message(null, -1), TestContext.Current.CancellationToken);

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public void Command_ExposesTheInnerHandler()
    {
        var inner = new RecordingCommandHandler();

        Assert.Same(inner, new ValidatingCommandHandler<Message, string>(inner, Both).Inner);
    }

    [Fact]
    public async Task ARejectedMessage_IsNeverPassedToTheValidatorsAsNull()
    {
        var decorator = new ValidatingQueryHandler<Message, string>(new RecordingQueryHandler(), Both);

        await Assert.ThrowsAsync<ArgumentNullException>(() => decorator.HandleAsync(null!, TestContext.Current.CancellationToken));
    }
}
