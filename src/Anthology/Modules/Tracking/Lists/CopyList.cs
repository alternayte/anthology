using Anthology.Kernel;
using Deedbox;
using FluentValidation;

namespace Anthology.Modules.Tracking;

public static class CopyList
{
    public sealed record Command(
        string Name,
        Guid UserId,
        Guid ListId,
        Guid NewListId,
        DateTimeOffset At
    ) : ICommand<Result<CuratedListDto>>, ICuratedListCommand;

    public sealed class Validator : AbstractValidator<Command>
    {
        public Validator()
        {
            RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        }
    }

    public sealed class Handler(IEventStore store)
        : ICommandHandler<Command, Result<CuratedListDto>>
    {
        public async Task<Result<CuratedListDto>> Handle(Command command, CancellationToken ct)
        {
            var source = await store.Load<CuratedListState>(StreamId.From(command.ListId), ct);
            var decision = CuratedList.Decide(source.State, command);
            if (decision.IsError)
                return decision.Error;

            await store
                .WithMetadata(m => TrackingMetadata.For(m, command.UserId))
                .Append(
                    StreamId.From(command.NewListId),
                    ExpectedVersion.NoStream,
                    decision.Value,
                    ct
                );

            return new CuratedListDto(
                command.NewListId,
                command.Name,
                source.State.Description,
                ListVisibility.Private,
                source.State.Items.Count
            );
        }
    }
}
