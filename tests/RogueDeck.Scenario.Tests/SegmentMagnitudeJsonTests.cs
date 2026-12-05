using System.Text.Json;
using RogueDeck.Core.Combat;
using RogueDeck.Scenario.Authoring;

namespace RogueDeck.Scenario.Tests;

// A passive spec whose magnitude is read from segmented health survives the wire: the kind and its parameter come
// back, and a spec without one writes nothing new (documents from before the field round-trip unchanged).
public class SegmentMagnitudeJsonTests
{
    [Fact]
    public void Segment_magnitudes_round_trip()
    {
        var data = new StatusData
        {
            Id = "bats",
            UsesStacks = true,
            Tags = [StandardCombatIds.HealthSegmentsTag.value],
            PassiveModifiers =
            [
                new PassiveModifierData(PassiveModifierPipeline.HealthLoss, PassiveModifierOperation.ClampMax, 2,
                    RestrictDamageKind: null, SegmentMagnitude: SegmentMagnitude.SegmentLimit),
                new PassiveModifierData(PassiveModifierPipeline.TurnStartDraw, PassiveModifierOperation.AddFlat, 5,
                    Priority: 0, RestrictDamageKind: null, SegmentMagnitude: SegmentMagnitude.SegmentDraw),
            ],
        };

        var back = JsonSerializer.Deserialize<StatusData>(JsonSerializer.Serialize(data))!;
        var specs = back.ToBlueprint().PassiveModifiers;

        var limit = Assert.IsType<SegmentLimitMagnitude>(specs[0].MagnitudeExpression);
        Assert.Equal(2, limit.SegmentsPerHit);
        var draw = Assert.IsType<SegmentDrawMagnitude>(specs[1].MagnitudeExpression);
        Assert.Equal(5, draw.BaseDraw);

        // And back to data again: the same face.
        Assert.Equal(data.PassiveModifiers, StatusData.From(back.ToBlueprint()).PassiveModifiers);
    }

    [Fact]
    public void A_plain_spec_writes_no_segment_field()
    {
        var plain = new PassiveModifierData(PassiveModifierPipeline.DamageReceived, PassiveModifierOperation.AddFlat, 1);
        Assert.DoesNotContain("SegmentMagnitude", JsonSerializer.Serialize(plain));
    }
}
