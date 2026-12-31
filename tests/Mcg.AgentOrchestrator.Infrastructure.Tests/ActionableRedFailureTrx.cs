internal static class ActionableRedFailureTrx
{
    internal static void WriteFailureTrx(string path, string testName) =>
        FindingFailureFixture.WriteFailureTrx(path, testName);
}
