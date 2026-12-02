using Sanare.Core.Agents;

var options = OmniRouteOptions.FromEnvironment();
Console.WriteLine($"Asking '{options.Model}' via {options.BaseUrl}");

await using var factory = new CopilotAgentFactory(options);
var agent = await factory.CreateAsync("You are a calculator. Reply with the numeric result only.");

var response = await agent.RunAsync("What is 1 + 1?");
Console.WriteLine($"1 + 1 = {response.Text.Trim()}");
