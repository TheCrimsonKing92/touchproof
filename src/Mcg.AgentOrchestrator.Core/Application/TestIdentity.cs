namespace Mcg.AgentOrchestrator.Core;

public sealed class TestIdentity
{
    public string Namespace { get; }
    public string OuterClass { get; }
    public IReadOnlyList<string> NestedClassChain { get; }
    public string Method { get; }
    public string DataCaseSuffix { get; }

    private TestIdentity(string ns, string outerClass, List<string> nested, string method, string suffix)
    {
        Namespace = ns;
        OuterClass = outerClass;
        NestedClassChain = nested.AsReadOnly();
        Method = method;
        DataCaseSuffix = suffix;
    }

    public static TestIdentity Parse(string identity)
    {
        ArgumentNullException.ThrowIfNull(identity);

        // A generic list belongs to the class if a method separator follows it.
        var depth = 0;
        var namespaceDot = -1;
        var methodDot = -1;
        var suffix = identity.Length;
        for (var i = 0; i < identity.Length; i++)
        {
            var character = identity[i];
            if (character == '<')
            {
                if (depth == 0) suffix = Math.Min(suffix, i);
                depth++;
            }
            else if (depth > 0)
            {
                if (character == '>') depth--;
            }
            else if (character is '(' or '[')
            {
                suffix = Math.Min(suffix, i);
                break;
            }
            else if (character == '.')
            {
                namespaceDot = methodDot;
                methodDot = i;
                suffix = identity.Length;
            }
        }

        var classEnd = methodDot < 0 ? suffix : methodDot;
        var start = namespaceDot + 1;
        string? outer = null;
        var nested = new List<string>();
        depth = 0;
        for (var i = start; i <= classEnd; i++)
        {
            if (i == classEnd || (identity[i] == '+' && depth == 0))
            {
                if (outer is null) outer = identity[start..i];
                else nested.Add(identity[start..i]);
                start = i + 1;
            }
            else if (identity[i] == '<') depth++;
            else if (identity[i] == '>' && depth > 0) depth--;
        }
        var method = methodDot < 0 ? "" : identity[(methodDot + 1)..suffix];
        return new TestIdentity(identity[..Math.Max(0, namespaceDot)], outer!, nested, method, identity[suffix..]);
    }
}
