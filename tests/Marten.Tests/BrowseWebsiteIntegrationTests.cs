using Marten.Agents;
using Marten.Storage;
using Marten.Tools;

namespace Marten.Tests;

public sealed class BrowseWebsiteIntegrationTests {
	[Fact]
	public async Task DirectToolUsesExistingTurnAndModelSlotsAndDoesNotPassAmbientContext() {
		using var dir = new TempDir();
		var realModel = new FakeBackend();
		var url = new Uri("https://example.org/start");
		var tools = new ToolRegistry().Add(new BrowseWebsiteTool(
			(uri, _, _) => Task.FromResult(new WebPage(uri, "Fixture", "the answer is blue", [])), Agent.CompleteWebsiteRead));
		var config = new Config { MaxRunningAgents = 1, MaxConcurrentModelCalls = 1, Model = "fake-1", Effort = "low" };
		var manager = new AgentManager(new Home(dir.File("home")), config, realModel, tools);
		var agent = manager.CreateChat("one slot fixture", dir.Path);
		var args = """{"url":"https://example.org/start","instructions":"Find the answer."}""";
		realModel.Script.Enqueue(_ => FakeBackend.Call("browse", "browse_website", args));
		realModel.Script.Enqueue(_ => FakeBackend.Say("""{"markdown":"**Blue** [1]."}"""));
		realModel.Script.Enqueue(_ => FakeBackend.Say("Done."));
		agent.Send(new Inbound("Sera", "Ambient chat string must not travel", SendMode.Queued));
		await Wait.Until(() => agent.Transcript.Last?.Kind == EntryKind.Idle && agent.PendingCount == 0);
		Assert.Equal(3, realModel.Requests.Count);
		var delegated = realModel.Requests[1];
		Assert.Equal("deepseek-flash", delegated.Model);
		Assert.Equal("xhigh", delegated.Effort);
		Assert.Contains("the answer is blue", Assert.Single(delegated.History).Text);
		Assert.DoesNotContain("Ambient chat string", delegated.History[0].Text);
		Assert.Empty(delegated.Tools);
		Assert.Equal(("fake-1", "low"), (realModel.Requests[2].Model, realModel.Requests[2].Effort));
		var finding = Assert.Single(agent.Transcript.Entries, e => e.Kind == EntryKind.ToolResult);
		Assert.NotEqual(true, finding.IsError);
		Assert.Contains("**Blue**", finding.Text);
		Assert.Contains(url.AbsoluteUri, finding.Text);
	}
}
