/*
 *  ZAssistant, the personal LLM Assistant.
 *  Copyright (C) 2026 by Sergey V. Zhdanovskih.
 *
 *  Licensed under the GNU General Public License (GPL) v3.
 *  See LICENSE file in the project root for full license information.
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ZLMKit.Utilities;

namespace ZLMKit.Services;

public class FileSystemService : IFileSystem
{
    // Safety limits: the stdio host is a single-threaded loop and the HTTP host processes
    // requests in parallel; in both cases an unrestricted operation can hang the loop
    // or exhaust memory. Internal static to allow adjusting in tests.
    internal static TimeSpan RegexMatchTimeout = TimeSpan.FromMilliseconds(2000);
    private const long MaxReadFileBytes = 10 * 1024 * 1024;   // 10 MB for text operations
    private const long MaxImageFileBytes = 20 * 1024 * 1024;  // 20 MB for binary streams (base64 inflates 4/3)
    private const long MaxGrepFileBytes = 2 * 1024 * 1024;    // 2 MB per file scanned by grep
    private const int MaxGrepResults = 500;
    private const int MaxGrepDepth = 16;

    private readonly HashSet<string> _allowedDirectories;

    public FileSystemService(IEnumerable<string> allowedDirectories)
    {
        if (allowedDirectories == null || !allowedDirectories.Any()) {
            throw new ArgumentException("Must allow at least one directory.");
        }

        _allowedDirectories = allowedDirectories
            .Select(Path.GetFullPath)
            .ToHashSet();
    }

    // Path comparison is case-insensitive only on case-insensitive filesystems
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private bool IsAllowedPath(string fullPath)
    {
        return _allowedDirectories.Any(allowed =>
            fullPath.Equals(allowed, PathComparison) ||
            fullPath.StartsWith(allowed + Path.DirectorySeparatorChar, PathComparison));
    }

    private string ValidateAndGetPath(string requestedPath)
    {
        string fullPath = Path.IsPathFullyQualified(requestedPath)
            ? Path.GetFullPath(requestedPath)
            : ResolveRelativePath(requestedPath);

        if (!IsAllowedPath(fullPath)) {
            throw new UnauthorizedAccessException($"Access denied: Path '{requestedPath}' is outside allowed directories.");
        }

        return fullPath;
    }

    private string ResolveRelativePath(string requestedPath)
    {
        // A relative path is anchored to the first allowed directory
        // where the requested file or directory actually exists
        foreach (var allowed in _allowedDirectories) {
            var candidate = Path.GetFullPath(requestedPath, allowed);
            if (File.Exists(candidate) || Directory.Exists(candidate)) {
                return candidate;
            }
        }

        // Nothing exists: anchor to the first directory to produce a meaningful error
        return Path.GetFullPath(requestedPath, _allowedDirectories.First());
    }

    private static void CheckReadSize(string validPath, long maxBytes)
    {
        var fileInfo = new FileInfo(validPath);
        if (fileInfo.Exists && fileInfo.Length > maxBytes) {
            throw new InvalidOperationException($"File is too large: {fileInfo.Length:N0} bytes (limit: {maxBytes:N0}). Read it in parts using offset/limit.");
        }
    }

    public string ReadFile(string path)
    {
        string validPath = ValidateAndGetPath(path);
        CheckReadSize(validPath, MaxReadFileBytes);
        return File.ReadAllText(validPath, Encoding.UTF8);
    }

    public string ReadFile(string path, int offset, int limit)
    {
        string validPath = ValidateAndGetPath(path);
        CheckReadSize(validPath, MaxReadFileBytes);
        string[] lines = File.ReadAllLines(validPath, Encoding.UTF8);

        if (offset < 0 || offset >= lines.Length) {
            throw new ArgumentOutOfRangeException(nameof(offset), $"Offset {offset} is out of range. File has {lines.Length} lines.");
        }

        if (limit <= 0) {
            throw new ArgumentOutOfRangeException(nameof(limit), "Limit must be greater than 0.");
        }

        int endIndex = Math.Min(offset + limit, lines.Length);
        string[] selectedLines = new string[endIndex - offset];
        Array.Copy(lines, offset, selectedLines, 0, selectedLines.Length);

        return string.Join(Environment.NewLine, selectedLines);
    }

    public Stream ReadStream(string path)
    {
        string validPath = ValidateAndGetPath(path);
        CheckReadSize(validPath, MaxImageFileBytes);
        return File.OpenRead(validPath);
    }

    public void WriteFile(string path, string content)
    {
        string validPath = ValidateAndGetPath(path);
        string directory = Path.GetDirectoryName(validPath);
        if (directory != null && !Directory.Exists(directory)) {
            Directory.CreateDirectory(directory);
        }
        File.WriteAllText(validPath, content, Encoding.UTF8);
    }

    public void CreateDirectory(string path)
    {
        string validPath = ValidateAndGetPath(path);
        Directory.CreateDirectory(validPath);
    }

    public List<string> ListDirectory(string path)
    {
        string validPath = ValidateAndGetPath(path);
        var entries = new List<string>();

        foreach (var dir in Directory.GetDirectories(validPath)) {
            entries.Add($"[DIR] {Path.GetFileName(dir)}");
        }
        foreach (var file in Directory.GetFiles(validPath)) {
            entries.Add($"[FILE] {Path.GetFileName(file)}");
        }

        return entries;
    }

    public void MoveFile(string source, string destination)
    {
        string validSource = ValidateAndGetPath(source);
        string validDest = ValidateAndGetPath(destination);

        if (File.Exists(validSource)) {
            File.Move(validSource, validDest, overwrite: true);
        } else if (Directory.Exists(validSource)) {
            Directory.Move(validSource, validDest);
        } else {
            throw new FileNotFoundException($"Source path not found: {source}");
        }
    }

    public List<string> GrepSearch(string path, string pattern)
    {
        string validPath = ValidateAndGetPath(path);
        var results = new List<string>();

        Regex regex;
        try {
            regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, RegexMatchTimeout);
        } catch (ArgumentException ex) {
            throw new ArgumentException($"Invalid search pattern: {ex.Message}");
        }

        var files = Directory.Exists(validPath)
            ? Directory.GetFiles(validPath, "*", new EnumerationOptions {
                  RecurseSubdirectories = true,
                  MaxRecursionDepth = MaxGrepDepth,
                  IgnoreInaccessible = true
              })
            : new[] { validPath };

        int skippedBinary = 0;
        int skippedSize = 0;
        bool truncated = false;

        foreach (var file in files) {
            if (results.Count >= MaxGrepResults) {
                truncated = true;
                break;
            }

            try {
                string validFilePath = ValidateAndGetPath(file);

                var fileInfo = new FileInfo(validFilePath);
                if (fileInfo.Length > MaxGrepFileBytes) {
                    skippedSize++;
                    continue;
                }

                if (IsBinaryFile(validFilePath)) {
                    skippedBinary++;
                    continue;
                }

                var lines = File.ReadAllLines(validFilePath, Encoding.UTF8);
                for (int i = 0; i < lines.Length; i++) {
                    if (regex.IsMatch(lines[i])) {
                        if (results.Count >= MaxGrepResults) {
                            truncated = true;
                            break;
                        }
                        results.Add($"{Path.GetRelativePath(validPath, validFilePath)}: Line {i + 1}: {lines[i].Trim()}");
                    }
                }

                if (truncated) break;
            } catch (RegexMatchTimeoutException) {
                // A timeout on one file will most likely repeat on all the others:
                // abort with a clear error instead of silently incomplete results.
                throw;
            } catch (Exception) {
                // Skip files without access rights or with undecodable content
            }
        }

        if (skippedBinary > 0) results.Add($"[binary files skipped: {skippedBinary}]");
        if (skippedSize > 0) results.Add($"[oversized files skipped: {skippedSize}]");
        if (truncated) results.Add($"[results truncated at {MaxGrepResults}]");

        return results;
    }

    private static bool IsBinaryFile(string path)
    {
        try {
            var buffer = new byte[8192];
            using (var stream = File.OpenRead(path)) {
                int read = stream.Read(buffer, 0, buffer.Length);
                return Array.IndexOf(buffer, (byte)0, 0, read) >= 0;
            }
        } catch {
            return false;
        }
    }

    public List<string> GetFileInfo(IRuntimeContext context, string path)
    {
        string validPath = ValidateAndGetPath(path);
        var info = new List<string>();

        if (File.Exists(validPath)) {
            var fileInfo = new FileInfo(validPath);
            info.Add($"type: file");
            info.Add($"size_bytes: {fileInfo.Length}");
            info.Add($"created: {fileInfo.CreationTime.ToString(context.DefaultTimeFormat)}");
            info.Add($"modified: {fileInfo.LastWriteTime.ToString(context.DefaultTimeFormat)}");
        } else if (Directory.Exists(validPath)) {
            var dirInfo = new DirectoryInfo(validPath);
            info.Add($"type: directory");
            info.Add($"created: {dirInfo.CreationTime.ToString(context.DefaultTimeFormat)}");
            info.Add($"modified: {dirInfo.LastWriteTime.ToString(context.DefaultTimeFormat)} ");
        } else {
            throw new FileNotFoundException($"Path not found: {path}");
        }

        return info;
    }

    public void AppendToFile(string path, string content)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentNullException(nameof(path));

        string validPath = ValidateAndGetPath(path);
        string contentToAppend = Environment.NewLine + content;
        File.AppendAllText(validPath, contentToAppend, Encoding.UTF8);
    }

    public bool UpdateInFile(string path, string pattern, string replacement)
    {
        if (string.IsNullOrEmpty(path))
            throw new ArgumentNullException(nameof(path));

        if (string.IsNullOrEmpty(pattern))
            throw new ArgumentNullException(nameof(pattern));

        string validPath = ValidateAndGetPath(path);
        CheckReadSize(validPath, MaxReadFileBytes);
        string originalContent = File.ReadAllText(validPath);

        //Regex regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        Regex regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.Singleline, RegexMatchTimeout);

        // No matches: the file is left untouched
        if (!regex.IsMatch(originalContent)) {
            return false;
        }

        // MatchEvaluator keeps the replacement literal: '$' sequences are not
        // treated as substitution patterns, and escapes stay as typed.
        string newContent = regex.Replace(originalContent, match => replacement);
        File.WriteAllText(validPath, newContent, Encoding.UTF8);
        return true;
    }
}
