public sealed class DiscoveryExitHandlerPolicyTests
{
    [Theory]
    [InlineData(false, "--filter-class", "*SomeTests*", "--list-tests", "json")]
    [InlineData(true)]
    [InlineData(true, "--filter-class", "*SomeTests*")]
    [InlineData(true, "--list-tests-extra")]
    public void ExitWorkIsSkippedOnlyForTheExactListTestsArgument(bool expected, params string[] args)
    {
        Assert.Equal(expected, DiscoveryExitHandlerPolicy.ShouldRegisterExitWork(args));
    }
}
