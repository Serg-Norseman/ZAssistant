using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using ZLMKit.Database;
using ZLMKit.MCP;
using ZLMKit.Protocols;
using ZLMKit.Utilities;

namespace ZLMKit.Tests;

public class MCPToolTests
{
    protected readonly IRuntimeContext fContext;

    public MCPToolTests()
    {
        fContext = new TestRuntimeContext();
    }

    /// <summary>
    /// Points the static LLMDatabase at a fixture-specific file. Call from
    /// OneTimeSetUp of every database fixture: NUnit runs fixtures sequentially,
    /// so switching the static path per fixture removes the shared-state dependency.
    /// </summary>
    protected static void InitDatabase(string fixtureName)
    {
        LLMDatabase.SetDBPath(Path.Combine(SysUtils.GetBinPath(), $"test_{fixtureName}.db"));
    }

    public static List<MCPContent> ExecTool(BaseTool tool, IRuntimeContext context, string jsonString)
    {
        using var doc = JsonDocument.Parse(jsonString);
        JsonElement args = doc.RootElement;
        return tool.ExecuteTool(context, args);
    }
}


public class TestRuntimeContext : IRuntimeContext
{
    public IMCPServer Server { get; } = null;

    public string DefaultTimeFormat { get { return "yyyy-MM-dd HH:mm:ss"; } }

    public bool MemoryEnabled => true;

    public bool ProfileEnabled => true;

    public bool TasksEnabled => true;

    public bool FTSEnabled { get; set; }

    public IMCPServer MCPServer { get; set; }

    public TestRuntimeContext()
    {
        FTSEnabled = true;
    }

    public T Get<T>() where T : class
    {
        return null;
    }
}
