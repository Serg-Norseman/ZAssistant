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
using System.Text.RegularExpressions;
using NUnit.Framework;
using ZLMKit.Services;

namespace ZLMKit.Tests;

[TestFixture]
public class FileSystemServiceTests
{
    private string fRoot;
    private FileSystemService fFileSystem;

    [OneTimeSetUp]
    public void Setup()
    {
        fRoot = Path.Combine(Path.GetTempPath(), "zlmsvc_tests_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(fRoot);
        fFileSystem = new FileSystemService(new[] { fRoot });
    }

    [OneTimeTearDown]
    public void Teardown()
    {
        try { Directory.Delete(fRoot, true); } catch { }
    }

    private string MakeDir(string name)
    {
        string dir = Path.Combine(fRoot, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Test]
    public void Sandbox_BlocksOutsidePath()
    {
        string outside = Path.Combine(Path.GetTempPath(), "definitely_missing_zlm.txt");
        Assert.Throws<UnauthorizedAccessException>(() => fFileSystem.ReadFile(outside));
        Assert.Throws<UnauthorizedAccessException>(() => fFileSystem.ReadFile("../outside.txt"));
    }

    [Test]
    public void ReadFile_SizeLimit()
    {
        string dir = MakeDir("read");
        string big = Path.Combine(dir, "big.txt");
        File.WriteAllBytes(big, new byte[10 * 1024 * 1024 + 1]);

        Assert.Throws<InvalidOperationException>(() => fFileSystem.ReadFile(big));
        Assert.Throws<InvalidOperationException>(() => fFileSystem.ReadFile(big, 0, 10));

        string small = Path.Combine(dir, "small.txt");
        File.WriteAllText(small, "hello");
        Assert.AreEqual("hello", fFileSystem.ReadFile(small));
    }

    [Test]
    public void GrepSearch_SkipsBinaryAndOversized()
    {
        string dir = MakeDir("grep");
        File.WriteAllBytes(Path.Combine(dir, "data.bin"), new byte[] { 0x4E, 0x00, 0x4D });

        var bigSb = new StringBuilder();
        bigSb.AppendLine("needle here");
        while (bigSb.Length < 2 * 1024 * 1024 + 1024) bigSb.AppendLine("filler");
        File.WriteAllText(Path.Combine(dir, "big.log"), bigSb.ToString());

        File.WriteAllText(Path.Combine(dir, "normal.txt"), "needle found\n");

        var results = fFileSystem.GrepSearch(dir, "needle");

        Assert.IsTrue(results.Any(l => l.Contains("normal.txt: Line 1")), "normal file must be found");
        Assert.IsFalse(results.Any(l => l.Contains("data.bin")), "binary file must be skipped");
        Assert.IsFalse(results.Any(l => l.Contains("big.log")), "oversized file must be skipped");
        Assert.IsTrue(results.Any(l => l.StartsWith("[binary files skipped: 1]")));
        Assert.IsTrue(results.Any(l => l.StartsWith("[oversized files skipped: 1]")));
    }

    [Test]
    public void GrepSearch_TruncatesResults()
    {
        string dir = MakeDir("trunc");
        File.WriteAllLines(Path.Combine(dir, "many.txt"), Enumerable.Repeat("hit", 600).ToArray());

        var results = fFileSystem.GrepSearch(dir, "hit");

        Assert.AreEqual(501, results.Count); // 500 matches + truncation marker
        Assert.IsTrue(results[500].StartsWith("[results truncated at 500]"));
    }

    [Test]
    public void GrepSearch_DepthLimit()
    {
        string dir = MakeDir("depth");

        string mid = dir;
        for (int i = 0; i < 10; i++) mid = Path.Combine(mid, "m" + i);
        Directory.CreateDirectory(mid);
        File.WriteAllText(Path.Combine(mid, "mid.txt"), "needle mid\n");

        string deep = dir;
        for (int i = 0; i < 20; i++) deep = Path.Combine(deep, "d" + i);
        Directory.CreateDirectory(deep);
        File.WriteAllText(Path.Combine(deep, "deep.txt"), "needle deep\n");

        var results = fFileSystem.GrepSearch(dir, "needle");

        Assert.IsTrue(results.Any(l => l.Contains("mid.txt")), "file within depth limit must be found");
        Assert.IsFalse(results.Any(l => l.Contains("deep.txt")), "file beyond depth limit must be skipped");
    }

    [Test]
    public void GrepSearch_RegexTimeout()
    {
        var savedTimeout = FileSystemService.RegexMatchTimeout;
        FileSystemService.RegexMatchTimeout = TimeSpan.FromMilliseconds(100);
        try {
            string dir = MakeDir("timeout");
            // (a|aa)+$ is not "auto-atomized" by the .NET 8 regex engine
            // (unlike the classic (a+)+$), so it backtracks exponentially.
            File.WriteAllText(Path.Combine(dir, "t.txt"), new string('a', 30) + "b\n");
            Assert.Throws<RegexMatchTimeoutException>(() => fFileSystem.GrepSearch(dir, "(a|aa)+$"));
        } finally {
            FileSystemService.RegexMatchTimeout = savedTimeout;
        }
    }

    [Test]
    public void GrepSearch_InvalidPattern()
    {
        string dir = MakeDir("badregex");
        Assert.Throws<ArgumentException>(() => fFileSystem.GrepSearch(dir, "(["));
    }

    [Test]
    public void UpdateInFile_BasicReplace()
    {
        string dir = MakeDir("update");
        string file = Path.Combine(dir, "u.txt");
        File.WriteAllText(file, "hello world");

        Assert.IsTrue(fFileSystem.UpdateInFile(file, "world", "ZLM"));
        Assert.AreEqual("hello ZLM", File.ReadAllText(file));
    }

    [Test]
    public void UpdateInFile_NoMatch_FileUntouched()
    {
        string dir = MakeDir("update_nomatch");
        string file = Path.Combine(dir, "u.txt");
        string original = "unchanged content";
        File.WriteAllText(file, original);

        Assert.IsFalse(fFileSystem.UpdateInFile(file, "zzz_pattern_zzz", "new"));
        Assert.AreEqual(original, File.ReadAllText(file));
    }

    [Test]
    public void UpdateInFile_ReplacementIsLiteral()
    {
        string dir = MakeDir("update_literal");
        string file = Path.Combine(dir, "u.txt");
        File.WriteAllText(file, "value = 10");

        // '$' sequences and backslashes must not be interpreted
        Assert.IsTrue(fFileSystem.UpdateInFile(file, "10", "$&\\n$(price)"));
        Assert.AreEqual("value = $&\\n$(price)", File.ReadAllText(file));
    }

    [Test]
    public void RelativePath_ResolvedAgainstAnyAllowedDirectory()
    {
        string dirA = MakeDir("rel_a");
        string dirB = MakeDir("rel_b");
        var multiFs = new FileSystemService(new[] { dirA, dirB });

        File.WriteAllText(Path.Combine(dirB, "b.txt"), "in B");

        // The relative path lands inside the second allowed directory
        Assert.AreEqual("in B", multiFs.ReadFile("b.txt"));

        // A non-existent relative path anchors to the first directory (plain FileNotFound)
        Assert.Throws<FileNotFoundException>(() => multiFs.ReadFile("missing.txt"));
    }
}
