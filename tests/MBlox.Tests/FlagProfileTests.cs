using MBlox.Core.FastFlags;

namespace MBlox.Tests;

public sealed class FlagProfileTests
{
    [Fact]
    public void PresetsRoundTripAndHaveDistinctNames()
    {
        Assert.Equal(3, FlagProfile.Presets.Select(p => p.Name).Distinct().Count());
        foreach (var preset in FlagProfile.Presets)
            Assert.Equal(preset.Json, FlagProfile.Parse(preset.Name, preset.Json).Json);
    }

    [Fact]
    public void EveryAllowedFlagRequiresItsDeclaredType()
    {
        Assert.Equal(18, FlagProfile.Allowed.Count);
        foreach (var (key, type) in FlagProfile.Allowed)
        {
            string correct = type == FlagType.Integer ? "2" : "true";
            string wrong = type == FlagType.Integer ? "false" : "0";
            FlagProfile.Parse("Test", $"{{\"{key}\":{correct}}}");
            Assert.Throws<FlagException>(() => FlagProfile.Parse("Test", $"{{\"{key}\":{wrong}}}"));
        }
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("{\"FFlagUnknown\": true}")]
    [InlineData("{\"fflagDebugSkyGray\": true}")]
    [InlineData("{\"FFlagDebugSkyGray\": \"true\"}")]
    [InlineData("{\"DFIntTextureQualityOverride\": \"2\"}")]
    [InlineData("{\"DFIntTextureQualityOverride\": 4}")]
    [InlineData("{\"DFIntTextureQualityOverride\": -1}")]
    [InlineData("{\"FIntDebugForceMSAASamples\": 3}")]
    [InlineData("{\"FIntFRMMaxGrassDistance\": 0.1}")]
    [InlineData("{\"FIntFRMMaxGrassDistance\": 2147483648}")]
    [InlineData("{\"FFlagDebugSkyGray\": null}")]
    [InlineData("{\"FFlagDebugSkyGray\": true,\"FFlagDebugSkyGray\":false}")]
    [InlineData("{\"FFlagDebugGraphicsPreferVulkan\": true,\"FFlagDebugGraphicsPreferD3D11\": true}")]
    public void RejectsInvalidProfile(string json) =>
        Assert.Throws<FlagException>(() => FlagProfile.Parse("Test", json));

    [Theory]
    [InlineData(" ")]
    [InlineData("../bad")]
    [InlineData("C:\\bad")]
    [InlineData("bad:config")]
    public void ValidatesProfileName(string name) =>
        Assert.Throws<FlagException>(() => FlagProfile.Parse(name, FlagProfile.Presets[0].Json));
}
