using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mcg.AgentOrchestrator.Core;
using Mcg.AgentOrchestrator.Infrastructure;

// Parallel-safe. Each test uses in-memory fixtures with fixed key material.
public sealed class ClaudeApiHoldIdentityRewriterTests
{
    private const string ApiKey = "fixture-api-key-for-hold-rewrite";
    private const string OtherApiKey = "different-fixture-api-key";

    private readonly ClaudeApiHoldFingerprint _fingerprint = ClaudeApiHoldFingerprint.FromSecret(new byte[32]);

    [Theory]
    [InlineData(ApiKey)]
    [InlineData(" " + ApiKey + " ")]
    public void Rewrite_VerifiedLegacyIdentity_ReturnsKeyedIdentityWithOtherFieldsUnchanged(string apiKey)
    {
        var legacy = LegacyIdentity(apiKey);
        var dispatch = DispatchWithIdentity(legacy);

        var rewritten = ClaudeApiHoldIdentityRewriter.Rewrite(dispatch, apiKey, _fingerprint);

        Assert.NotSame(dispatch, rewritten);
        Assert.Equal(_fingerprint.Compute(apiKey), rewritten.ClaudeApiHoldIdentity);
        Assert.Matches("^api-[0-9a-f]{16}$", rewritten.ClaudeApiHoldIdentity);
        Assert.Equal(dispatch, rewritten with { ClaudeApiHoldIdentity = legacy });
        Assert.Equal(legacy, dispatch.ClaudeApiHoldIdentity);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("fixture/credentials")]
    public void Rewrite_AbsentOrNonApiIdentity_ReturnsSameInstance(string? identity)
    {
        var dispatch = DispatchWithIdentity(identity);

        Assert.Same(dispatch, ClaudeApiHoldIdentityRewriter.Rewrite(dispatch, ApiKey, _fingerprint));
    }

    [Theory]
    [InlineData(ApiKey)]
    [InlineData(OtherApiKey)]
    public void Rewrite_ShortIdentity_ReturnsSameInstance(string originalKey)
    {
        var dispatch = DispatchWithIdentity(_fingerprint.Compute(originalKey));

        Assert.Same(dispatch, ClaudeApiHoldIdentityRewriter.Rewrite(dispatch, ApiKey, _fingerprint));
    }

    [Fact]
    public void Rewrite_BareLegacyHash_ReturnsSameInstance()
    {
        var dispatch = DispatchWithIdentity(KeyHash(ApiKey));

        Assert.Same(dispatch, ClaudeApiHoldIdentityRewriter.Rewrite(dispatch, ApiKey, _fingerprint));
    }

    [Fact]
    public void Rewrite_LegacyIdentityForDifferentKey_ReturnsSameInstance()
    {
        var dispatch = DispatchWithIdentity(LegacyIdentity(OtherApiKey));

        Assert.Same(dispatch, ClaudeApiHoldIdentityRewriter.Rewrite(dispatch, ApiKey, _fingerprint));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public void Rewrite_BlankKey_ReturnsSameInstance(string? apiKey)
    {
        var dispatch = DispatchWithIdentity(LegacyIdentity(apiKey ?? ""));

        Assert.Same(dispatch, ClaudeApiHoldIdentityRewriter.Rewrite(dispatch, apiKey, _fingerprint));
    }

    [Fact]
    public void Rewrite_SecondPass_ReturnsRewrittenInstance()
    {
        var dispatch = DispatchWithIdentity(LegacyIdentity(ApiKey));
        var rewritten = ClaudeApiHoldIdentityRewriter.Rewrite(dispatch, ApiKey, _fingerprint);

        Assert.NotSame(dispatch, rewritten);
        Assert.Same(rewritten, ClaudeApiHoldIdentityRewriter.Rewrite(rewritten, ApiKey, _fingerprint));
    }

    [Fact]
    public void Rewrite_WithCurrentKeyPredicate_MatchesBothRenderedIdentities()
    {
        var dispatch = DispatchWithIdentity(LegacyIdentity(ApiKey));
        var rewritten = ClaudeApiHoldIdentityRewriter.Rewrite(dispatch, ApiKey, _fingerprint);
        var legacyKey = ProviderHoldBinding.From(dispatch).Key;
        var rewrittenKey = ProviderHoldBinding.From(rewritten).Key;
        bool IsCurrent(string identity) => _fingerprint.IsCurrentKeyIdentity(identity, ApiKey, StringComparison.Ordinal);

        Assert.NotEqual(legacyKey, rewrittenKey);
        Assert.True(ProviderHoldBinding.Matches(rewritten, rewrittenKey, IsCurrent));
        Assert.True(ProviderHoldBinding.Matches(rewritten, legacyKey, IsCurrent));
        Assert.False(ProviderHoldBinding.Matches(rewritten, legacyKey));
    }

    [Fact]
    public void Rewrite_ResultAndGuardErrors_ExcludeKeyAndLegacyHash()
    {
        var dispatch = DispatchWithIdentity(LegacyIdentity(ApiKey));
        var rewritten = ClaudeApiHoldIdentityRewriter.Rewrite(dispatch, ApiKey, _fingerprint);
        var missingDispatch = Assert.Throws<ArgumentNullException>(() =>
            ClaudeApiHoldIdentityRewriter.Rewrite(null!, ApiKey, _fingerprint));
        var missingFingerprint = Assert.Throws<ArgumentNullException>(() =>
            ClaudeApiHoldIdentityRewriter.Rewrite(dispatch, ApiKey, null!));

        AssertSecretFree(Assert.IsType<string>(rewritten.ClaudeApiHoldIdentity));
        AssertSecretFree(rewritten.ToString());
        AssertSecretFree(JsonSerializer.Serialize(rewritten));
        AssertSecretFree(missingDispatch.Message);
        AssertSecretFree(missingFingerprint.Message);
    }

    private static TaskDispatchRecord DispatchWithIdentity(string? identity) =>
        new("claude-cli", "fixture-command", ".", DateTimeOffset.UnixEpoch,
            ProviderName: "Anthropic", ModelName: "claude-sonnet-4-6",
            BriefVersion: 2, ClaudeApiHoldIdentity: identity);

    private static string LegacyIdentity(string apiKey) => "api-" + KeyHash(apiKey);

    private static string KeyHash(string apiKey) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(apiKey)));

    private static void AssertSecretFree(string text)
    {
        Assert.DoesNotContain(ApiKey, text, StringComparison.Ordinal);
        Assert.DoesNotMatch("[0-9a-fA-F]{64}", text);
    }
}
