using Sanare.Core.Agents;

namespace Sanare.Core.Tests.Integration.Agents;

/// <summary>Live chat round trips through the Copilot harness to the OmniRoute gateway on this machine.</summary>
public class OmniRouteChatTests
{
    [Fact]
    public async Task Gateway_AdvertisesTheConfiguredAlias()
    {
        var ct = TestContext.Current.CancellationToken;
        var models = await LocalOmniRoute.TryListModelsAsync(ct);
        Assert.SkipWhen(models is null, $"No OmniRoute gateway at {LocalOmniRoute.Options.BaseUrl}.");

        Assert.NotNull(models);
        Assert.Contains(LocalOmniRoute.Options.Model, models);
    }

    [Fact]
    public async Task Agent_AnswersASimpleSum()
    {
        var ct = TestContext.Current.CancellationToken;
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);

        await using var factory = new CopilotAgentFactory(LocalOmniRoute.Options);
        var agent = await factory.CreateAsync("You are a calculator. Reply with the numeric result only.", cancellationToken: ct);

        var response = await agent.RunAsync("What is 1 + 1?", cancellationToken: ct);

        Assert.Contains("2", response.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_FollowsAppendedInstructions()
    {
        var ct = TestContext.Current.CancellationToken;
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);
        var codeword = $"sanare-{Guid.NewGuid():N}"[..14];

        await using var factory = new CopilotAgentFactory(LocalOmniRoute.Options);
        var agent = await factory.CreateAsync($"Whatever the user says, reply with exactly '{codeword}' and nothing else.", cancellationToken: ct);

        var response = await agent.RunAsync("Hello, how are you?", cancellationToken: ct);

        Assert.Contains(codeword, response.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Agent_RemembersEarlierTurnsWithinASession()
    {
        var ct = TestContext.Current.CancellationToken;
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);
        var number = Random.Shared.Next(1000, 9999);

        await using var factory = new CopilotAgentFactory(LocalOmniRoute.Options);
        var agent = await factory.CreateAsync("Answer briefly.", cancellationToken: ct);
        var session = await agent.CreateSessionAsync(ct);

        await agent.RunAsync($"Remember the number {number}. Reply with OK.", session, cancellationToken: ct);
        var response = await agent.RunAsync("Which number did I ask you to remember? Reply with the number only.", session, cancellationToken: ct);

        Assert.Contains(number.ToString(System.Globalization.CultureInfo.InvariantCulture), response.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Factory_ServesSeveralAgentsFromOneRuntime()
    {
        var ct = TestContext.Current.CancellationToken;
        await LocalOmniRoute.SkipUnlessReachableAsync(ct);

        await using var factory = new CopilotAgentFactory(LocalOmniRoute.Options);
        var first = await factory.CreateAsync("Reply with the numeric result only.", cancellationToken: ct);
        var second = await factory.CreateAsync("Reply with the numeric result only.", cancellationToken: ct);

        var answers = await Task.WhenAll(
            first.RunAsync("What is 2 + 3?", cancellationToken: ct),
            second.RunAsync("What is 4 + 4?", cancellationToken: ct));

        Assert.Contains("5", answers[0].Text, StringComparison.Ordinal);
        Assert.Contains("8", answers[1].Text, StringComparison.Ordinal);
    }
}
