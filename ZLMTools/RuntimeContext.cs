/*
 *  ZAssistant, the personal LLM Assistant.
 *  Copyright (C) 2026 by Sergey V. Zhdanovskih.
 *
 *  Licensed under the GNU General Public License (GPL) v3.
 *  See LICENSE file in the project root for full license information.
 */

using System;
using System.IO;
using System.Linq;
using System.Text;
using BSLib;
using Microsoft.Extensions.Configuration;
using ZLMKit;
using ZLMKit.Database;
using ZLMKit.MCP;
using ZLMKit.Services;
using ZLMKit.Utilities;

namespace ZLMTools;

public class RuntimeContext : IRuntimeContext
{
    private readonly IMCPServer fMCPServer;
    private readonly FileSystemService fFileSystem;

    public string DefaultTimeFormat { get { return "yyyy-MM-dd HH:mm:ss"; } }

    public bool MemoryEnabled { get; private set; }

    public bool ProfileEnabled { get; private set; }

    public bool TasksEnabled { get; private set; }

    public bool FTSEnabled { get; private set; }

    public IMCPServer MCPServer
    {
        get { return fMCPServer; }
    }

    public RuntimeContext(IMCPServer mcpServer)
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(SysUtils.GetBinPath())
            .AddJsonFile("appsettings.json")
            .Build();

        // Relative paths are resolved against the executable directory, not the
        // current working directory (the host is usually started by an MCP client
        // with an arbitrary working directory).
        string ResolvePath(string path)
        {
            return Path.IsPathFullyQualified(path) ? path : Path.GetFullPath(path, SysUtils.GetBinPath());
        }

        bool GetFlag(string key)
        {
            bool.TryParse(config.GetSection(key).Value, out bool value);
            return value;
        }

        bool dbEnabled = GetFlag("LocalDatabase:Enabled");

        bool memoryEnabled = GetFlag("LocalDatabase:MemoryEnabled");
        bool profileEnabled = GetFlag("LocalDatabase:ProfileEnabled");
        bool tasksEnabled = GetFlag("LocalDatabase:TasksEnabled");
        bool ftsEnabled = GetFlag("LocalDatabase:FTSEnabled");

        // Database-dependent features must not run against an uninitialized database.
        if (!dbEnabled && (memoryEnabled || profileEnabled || tasksEnabled || ftsEnabled)) {
            Logger.GetLogger()?.WriteInfo("WARNING: LocalDatabase:Enabled is false - memory/profile/tasks features are forced off.");
            memoryEnabled = false;
            profileEnabled = false;
            tasksEnabled = false;
            ftsEnabled = false;
        }

        if (dbEnabled) {
            string dbPath = config.GetSection("LocalDatabase:Path").Value;
            if (string.IsNullOrWhiteSpace(dbPath))
                throw new InvalidOperationException("LocalDatabase:Path is not configured in appsettings.json.");
            LLMDatabase.SetDBPath(ResolvePath(dbPath));
        }

        MemoryEnabled = memoryEnabled;
        ProfileEnabled = profileEnabled;
        TasksEnabled = tasksEnabled;
        FTSEnabled = ftsEnabled;

        string strAllowedDirectories = config.GetSection("FileSystem:AllowedDirectories").Value;
        if (string.IsNullOrWhiteSpace(strAllowedDirectories))
            throw new InvalidOperationException("FileSystem:AllowedDirectories is not configured in appsettings.json.");

        var allowedDirectories = strAllowedDirectories
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => ResolvePath(dir))
            .ToArray();

        fMCPServer = mcpServer;
        fFileSystem = new FileSystemService(allowedDirectories);
    }

    public T Get<T>() where T : class
    {
        var typeToResolve = typeof(T);

        if (typeToResolve == typeof(IMCPServer)) {
            return fMCPServer as T;
        } else
        if (typeToResolve == typeof(IFileSystem)) {
            return fFileSystem as T;
        } else
        if (typeToResolve == typeof(ILogger)) {
            return Logger.GetLogger() as T;
        }

        return null;
    }

    public static void Initialize()
    {
        // Without this, an attempt to save a file with a non-Latin name
        // resulted in the name appearing in 866 encoding (system default).
        try {
            Console.InputEncoding = Encoding.UTF8;
            Console.OutputEncoding = Encoding.UTF8;
        } catch (IOException) {
            // The console is redirected or unavailable
        }

        Logger.Init(Path.Combine(SysUtils.GetBinPath(), "ZLMTools.log"));
        ZLMKit.MCP.MCPServer.SetLogger(Logger.GetLogger());
    }
}
