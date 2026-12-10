using Vigil.Contracts.Artifacts;
using Vigil.Contracts.Context;
using Vigil.Contracts.Memory;
using Vigil.Contracts.Persistence;
using Vigil.Orchestration.Context;

namespace Vigil.Orchestration.Tests;

/// <summary>
/// The context packet at its edges: the header without an investigation record, the token budget at exactly its limit
/// for artifacts and memory, the memory item cap and an empty memory block.
/// </summary>
public sealed class ContextBrokerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Without_an_investigation_record_the_header_holds_only_the_id()
    {
        var packet = ContextBroker.Build(Request(ContextPolicy.TaskOnly()), null, [], Now);

        packet.Text.Should().Be("<investigation id=\"inv-1\">\n</investigation>\n<task from=\"soc_manager\">Assess the host.</task>\n");
    }

    [Fact]
    public void An_artifact_that_fills_the_budget_exactly_is_included_and_one_token_less_omits_it()
    {
        var header = Header();
        var artifact = Pad(summary => Artifact("inv-1/ev-1", summary), a => header + ArtifactLine(a));
        var exact = (header + ArtifactLine(artifact)) / ContextBroker.CharsPerToken;
        var policy = new ContextPolicy([ArtifactKinds.Evidence], [], exact);

        var fits = ContextBroker.Build(Request(policy), null, [artifact], Now);
        var short1 = ContextBroker.Build(Request(policy with { MaxTokens = exact - 1 }), null, [artifact], Now);

        fits.Sources.Should().ContainSingle(s => s.Id == artifact.Id);
        fits.Text.Should().Contain($">{artifact.Summary}</artifact>\n").And.NotContain("<omitted");
        short1.Sources.Should().BeEmpty();
        short1.Text.Should().Contain("<omitted count=\"1\" reason=\"token budget\"/>").And.NotContain(artifact.Summary);
    }

    [Fact]
    public void A_memory_item_is_written_with_its_kind_ref_date_actor_and_shared_entities_escaped()
    {
        var hit = Hit("mem-1", "Isolate <b>LAPTOP-7</b> & check", "laptop-7", "10.0.0.5");

        var packet = ContextBroker.Build(Request(ContextPolicy.TaskOnly()), null, [], Now, [hit]);

        packet.Text.Should().Contain(
            "<memory-item kind=\"lesson\" ref=\"mem-1\" decided=\"2026-12-01\" by=\"lead&amp;co\" shared-entities=\"laptop-7, 10.0.0.5\">" +
            "Isolate &lt;b&gt;LAPTOP-7&lt;/b&gt; &amp; check</memory-item>\n");
        packet.Sources.Should().ContainSingle(s => s.Id == "mem-1" && s.Kind == MemoryKinds.Lesson);
    }

    [Fact]
    public void The_memory_policy_caps_the_number_of_items()
    {
        var policy = ContextPolicy.TaskOnly() with { Memory = new MemoryPolicy([MemoryKinds.Lesson], SharedEntityOnly: true, MaxItems: 1) };

        var packet = ContextBroker.Build(Request(policy), null, [], Now, [Hit("mem-1", "First."), Hit("mem-2", "Second.")]);

        packet.Sources.Select(s => s.Id).Should().Equal("mem-1");
        packet.Text.Should().NotContain("mem-2");
    }

    [Fact]
    public void Memory_items_that_fill_the_budget_exactly_are_included_and_the_next_one_over_is_left_out()
    {
        var header = Header();
        var first = Hit("mem-1", "Check the VPN logs first.");
        var second = Pad(text => Hit("mem-2", text), h => header + MemoryLine(first) + MemoryLine(h));
        var exact = (header + MemoryLine(first) + MemoryLine(second)) / ContextBroker.CharsPerToken;
        var policy = ContextPolicy.TaskOnly(exact);

        var both = ContextBroker.Build(Request(policy), null, [], Now, [first, second]);
        var one = ContextBroker.Build(Request(policy with { MaxTokens = exact - 1 }), null, [], Now, [first, second]);

        both.Sources.Select(s => s.Id).Should().Equal("mem-1", "mem-2");
        one.Sources.Select(s => s.Id).Should().Equal("mem-1");
        one.Text.Should().NotContain("ref=\"mem-2\"");
    }

    [Fact]
    public void No_memory_block_is_written_when_no_item_fits_and_the_packet_says_items_were_left_out()
    {
        var packet = ContextBroker.Build(Request(ContextPolicy.TaskOnly(maxTokens: 1)), null, [], Now, [Hit("mem-1", "Too long to fit.")]);

        packet.Text.Should().NotContain("<memory note").And.NotContain("mem-1")
            .And.Contain($"<memory omitted=\"1\" reason=\"token budget\" note=\"{ContextBroker.MemoryOmittedNote}\"/>\n");
        packet.Sources.Should().BeEmpty();
    }

    [Fact]
    public void A_padded_alert_that_fills_the_budget_on_its_own_does_not_push_the_lessons_out()
    {
        // HTML escaping grows a padded alert (a quote becomes six characters), so the header alone can fill the budget.
        var padded = new InvestigationRecord("inv-1", "suspicious-laptop", "EDR alert on LAPTOP-7. " + new string('"', 8_000), Now);
        var policy = ContextPolicy.TaskOnly(maxTokens: 3_000) with { Memory = new MemoryPolicy([MemoryKinds.Lesson], SharedEntityOnly: true, MaxItems: 3) };
        var lessons = new[] { Hit("mem-1", "LAPTOP-7 is the build server; its PowerShell is expected."), Hit("mem-2", "Check the VPN logs first.") };

        var packet = ContextBroker.Build(Request(policy), padded, [], Now, lessons);

        packet.Text.Length.Should().BeGreaterThan(policy.MaxTokens * ContextBroker.CharsPerToken, "the alert alone is over the budget");
        packet.Sources.Select(s => s.Id).Should().Equal("mem-1", "mem-2");
        packet.Text.Should().Contain("<memory note").And.NotContain("<memory omitted");
    }

    [Fact]
    public void Artifacts_leave_memory_its_share_of_the_budget_and_memory_that_does_not_fit_is_announced()
    {
        var policy = new ContextPolicy([ArtifactKinds.Evidence], [], MaxTokens: 1_000) with
        {
            Memory = new MemoryPolicy([MemoryKinds.Lesson], SharedEntityOnly: true, MaxItems: 3),
        };
        var artifacts = Enumerable.Range(1, 40).Select(i => Artifact($"inv-1/ev-{i}", new string('x', 200))).ToList();
        var lessons = new[] { Hit("mem-1", "First lesson."), Hit("mem-2", new string('y', 2_000)) };

        var packet = ContextBroker.Build(Request(policy), null, artifacts, Now, lessons);

        packet.Sources.Should().Contain(s => s.Id == "mem-1", "artifacts stopped short of memory's quarter of the budget");
        packet.Sources.Should().NotContain(s => s.Id == "mem-2");
        packet.Text.Should().Contain("<omitted count=").And.Contain("<memory omitted=\"1\" reason=\"token budget\"");
        packet.Text.Length.Should().BeLessThanOrEqualTo(policy.MaxTokens * ContextBroker.CharsPerToken, "within budget when the header fits");
    }

    private static ContextRequest Request(ContextPolicy policy) =>
        new("inv-1", "threat_intel", "soc_manager", "Assess the host.", "wf-1", 1, policy);

    /// <summary>The length of the packet before any data: the header and the task.</summary>
    private static int Header() => ContextBroker.Build(Request(ContextPolicy.TaskOnly()), null, [], Now).Text.Length;

    private static Artifact Artifact(string id, string summary) =>
        new(id, "inv-1", ArtifactKinds.Evidence, "query_network_connections", Now, "{}", "hash", "test", summary);

    private static int ArtifactLine(Artifact artifact) =>
        $"<artifact kind=\"{artifact.Kind}\" from=\"{artifact.CreatedBy}\" ref=\"{artifact.Id}\" sha256=\"{artifact.Sha256}\">{artifact.Summary}</artifact>\n".Length;

    private static MemoryHit Hit(string id, string text, params string[] shared)
    {
        var write = new MemoryWrite(id, MemoryScopes.Default, MemoryKinds.Lesson, "inv-0", "decision-1", "lead&co", "Alert.", [.. shared],
            null, null, text, "Reason.", new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        return new MemoryHit(new MemoryItem(write, MemoryStatuses.InUse, null, null, "hashing", 8, []), 0.9, [.. shared]);
    }

    private static int MemoryLine(MemoryHit hit) => ContextBroker.Build(
        Request(ContextPolicy.TaskOnly(100_000)), null, [], Now, [hit]).Text.Split('\n').Single(l => l.StartsWith("<memory-item", StringComparison.Ordinal)).Length + 1;

    /// <summary>Pads the text until <paramref name="length"/> is a whole number of tokens, so the budget can match it exactly.</summary>
    private static T Pad<T>(Func<string, T> create, Func<T, int> length)
    {
        var text = "Beaconing every 60 s";
        while (length(create(text)) % ContextBroker.CharsPerToken != 0)
        {
            text += ".";
        }

        return create(text);
    }
}
