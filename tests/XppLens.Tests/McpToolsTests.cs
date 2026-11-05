using System.Text.Json;

namespace XppLens.Tests;

public class McpToolsTests
{
    static Dictionary<string, JsonElement> Args(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    [Fact]
    public void Fitting_arguments_pass()
    {
        Assert.Null(McpTools.CheckArguments("xpp_method", Args("""{"objectName":"CustTable","method":"find","context":2}""")));
        // The MCP library reads a number given as text.
        Assert.Null(McpTools.CheckArguments("xpp_find", Args("""{"query":"Cust*","limit":"5"}""")));
        Assert.Null(McpTools.CheckArguments("xpp_status", null));
    }

    [Fact]
    public void Every_tool_argument_is_described()
    {
        // A parameter without [Description] is most likely a service the library injects: add its type to Injected,
        // or every call of that tool would be refused as missing an argument.
        foreach (var m in typeof(McpTools).GetMethods().Where(m => m.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolAttribute), false).Length > 0))
            foreach (var p in m.GetParameters().Where(p => p.ParameterType != typeof(Queries) && p.ParameterType != typeof(IndexService)))
                Assert.True(p.GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false).Length > 0,
                    $"{m.Name}({p.Name}) has no [Description]");
    }

    [Fact]
    public void Wrong_name_says_which_one_was_meant()
    {
        var problem = McpTools.CheckArguments("xpp_method", Args("""{"object":"CustTable","method":"find"}"""));
        Assert.Equal("xpp_method: missing required parameter 'objectName'; unknown parameter 'object' (did you mean 'objectName'?). "
                     + "Parameters: objectName (required), method, type, match, lines, context.", problem);
    }

    [Fact]
    public void Missing_and_mistyped_values_are_named()
    {
        Assert.StartsWith("xpp_find: missing required parameter 'query'.", McpTools.CheckArguments("xpp_find", Args("{}")));
        Assert.StartsWith("xpp_find: missing required parameter 'query'.", McpTools.CheckArguments("xpp_find", Args("""{"query":null}""")));
        Assert.StartsWith("xpp_find: parameter 'limit' must be a whole number, not \"abc\".",
            McpTools.CheckArguments("xpp_find", Args("""{"query":"x","limit":"abc"}""")));
        Assert.StartsWith("xpp_callers: parameter 'standard' must be true or false, not \"false\".",
            McpTools.CheckArguments("xpp_callers", Args("""{"objectName":"A","method":"b","standard":"false"}""")));
    }
}
