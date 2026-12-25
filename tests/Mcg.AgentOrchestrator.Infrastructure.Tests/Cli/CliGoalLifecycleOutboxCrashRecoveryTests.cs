using Mcg.AgentOrchestrator.App.Cli;

[Xunit.Collection(CliTestCollections.ConsoleSerialized)]
public sealed class CliGoalLifecycleOutboxCrashRecoveryTests : CliGoalLifecycleOutboxTestSupport
{
    [Xunit.Theory]
    [Xunit.InlineData("supersede")]
    [Xunit.InlineData("unpark")]
    public async Task CrashAfterAppendBeforeMark_WriterRetiresWithoutDuplicateLine(string command)
    {
        using var seed = await Seed.Create(command);
        Directory.CreateDirectory(seed.EventPath);
        Xunit.Assert.IsType<CliCommandHandlers.GoalLifecycleProjectionException>(Transition(seed, command).Error);
        var messages = await seed.Repository.ListOutboxMessagesAsync(GoalLifecycleEventOutbox.Kind);
        Xunit.Assert.Equal(command == "unpark" ? 1 : 3, messages.Count);
        Directory.Delete(seed.EventPath);

        // External projection completes, but the process exits before finalizing the outbox row.
        foreach (var message in messages)
            GoalLifecycleEventOutbox.AppendForMessage(seed.Workspace, message);
        if (command == "unpark")
            AssertOneLine(seed, EventType(command), Xunit.Assert.Single(messages).Id);
        else
            AssertClosureLines(seed.EventPath, seed.GoalId, EventType(command), messages);
        foreach (var message in messages)
            Xunit.Assert.NotNull(await seed.Repository.GetOutboxStateAsync(message.Id));

        Xunit.Assert.Null(ParkOther(seed).Error);

        if (command == "unpark")
            AssertOneLine(seed, EventType(command), Xunit.Assert.Single(messages).Id);
        else
            AssertClosureLines(seed.EventPath, seed.GoalId, EventType(command), messages);
        foreach (var message in messages)
            Xunit.Assert.Null(await seed.Repository.GetOutboxStateAsync(message.Id));
        Xunit.Assert.Empty(await seed.Repository.ListOutboxMessagesAsync(GoalLifecycleEventOutbox.Kind));
    }
}
