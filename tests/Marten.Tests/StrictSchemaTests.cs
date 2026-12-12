using System.Text.Json.Nodes;
using Marten.Agents;
using Marten.Board;
using Marten.Tools;

namespace Marten.Tests;

/// <summary>
/// A strict backend fails every call that carries even one non-strict schema, so the rules are enforced here and at
/// startup. The board tools are the ones that taught us: their acceptance list used oneOf, which no strict schema may.
/// </summary>
public class StrictSchemaTests {
	[Fact]
	public void EveryBoardToolSendsASchemaAStrictBackendAccepts() {
		AgentManager? manager = null;
		Func<AgentManager> get = () => manager!;
		ITool[] tools = [
			new BoardReadTool(get), new CardCreateTool(get), new CardUpdateTool(get), new CardMoveTool(get),
			new CardArchiveTool(get), new CardEvidenceTool(get), new CardDecideTool(get), new CardReplyTool(get),
			new CardWorkTool(get),
		];
		foreach(var tool in tools.Where(t => t.Strict))
			Assert.Empty(Schema.StrictErrors(tool.Parameters).Select(e => $"{tool.Name}{e}"));
	}

	[Fact]
	public void AUnionIsReportedWithItsPath() {
		var schema = new JsonObject {
			["type"] = "object", ["additionalProperties"] = false, ["required"] = new JsonArray(),
			["properties"] = new JsonObject {
				["list"] = new JsonObject {
					["type"] = "array",
					["items"] = new JsonObject { ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "string" }) },
				},
			},
		};
		var errors = Schema.StrictErrors(schema);
		Assert.Contains(errors, e => e.Contains("/properties/list/items/oneOf") && e.Contains("not supported"));
		Assert.Contains(errors, e => e.Contains("every property must be listed in required"));
	}

	[Fact]
	public void AnOpenObjectIsReported() {
		var schema = new JsonObject {
			["type"] = "object", ["properties"] = new JsonObject(), ["required"] = new JsonArray(),
		};
		Assert.Contains(Schema.StrictErrors(schema), e => e.Contains("additionalProperties: false"));
	}

	[Fact]
	public void AnAcceptanceCriterionIsOneObjectShape() {
		var schema = BoardScope.AcceptanceList("Criteria.");
		Assert.Empty(Schema.StrictErrors(schema));
		Assert.Equal("object", schema["items"]!["type"]!.GetValue<string>());
	}
}
