using System.Diagnostics;
using Apeiron.Core;

namespace Apeiron.Tests;

/// <summary>共通の prepare が作った架空データの、試験ごとに独立した複製。</summary>
public sealed class TestArea : IDisposable
{
    public const string MemoA = "20270101_1430_a1000000.md";
    public const string MemoB = "20270101_1432_b1000000.md";

    public static string Repository { get; } = FindRepository();
    private static readonly Lazy<string> Prepared = new(() =>
    {
        var folder = Directory.CreateTempSubdirectory("apeiron-prepared-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Directory.Delete(folder, recursive: true);
        Tool(folder, "prepare", "--candidate", "avalonia");
        return folder;
    });

    public string Root { get; } = Directory.CreateTempSubdirectory("apeiron-test-").FullName;
    public string WorkspaceFolder => Path.Combine(Root, "avalonia", "workspace");

    /// <param name="rawFolder">共通の prepare に渡す RAW のフォルダ。なければ代用画像で作る。</param>
    public TestArea(string? rawFolder = null)
    {
        if (rawFolder is not null)
        {
            Tool(Root, "prepare", "--candidate", "avalonia", "--photos", rawFolder);
            return;
        }
        foreach (var file in Directory.EnumerateFiles(Prepared.Value, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(Root, Path.GetRelativePath(Prepared.Value, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    /// <summary>K01〜K05 専用の試験領域。</summary>
    public static TestArea ForK() => new(k: true);

    private TestArea(bool k) => Tool(Root, "k-prepare", "--candidate", "avalonia");

    public Workspace Open() => Workspace.Open(WorkspaceFolder);

    public string PathOf(string relative) => Path.Combine(WorkspaceFolder, relative);
    public byte[] Bytes(string relative) => File.ReadAllBytes(PathOf(relative));
    public string Text(string relative) => File.ReadAllText(PathOf(relative));
    public string[] Names(string folder) => Directory.EnumerateFileSystemEntries(PathOf(folder))
        .Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>共通ツールをそのまま実行し、終了コードと出力を返す。</summary>
    public (int Code, string Output) Verify(string stage) =>
        Run("verify", "--candidate", "avalonia", "--stage", stage);
    public (int Code, string Output) Run(params string[] args) => Start(Root, args);

    private static void Tool(string root, params string[] args)
    {
        var (code, output) = Start(root, args);
        if (code != 0) throw new InvalidOperationException(output);
    }

    private static (int, string) Start(string root, string[] args)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        start.ArgumentList.Add(Path.Combine(Repository, "shared", "test-data", "testdata.py"));
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("--out");
        start.ArgumentList.Add(root);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }

    private static string FindRepository()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "shared", "schema.md")))
            folder = folder.Parent;
        return folder?.FullName ?? throw new InvalidOperationException("リポジトリが見つかりません");
    }

    public void Dispose()
    {
        // 先にリンクだけを消し、リンク先の中身には触れない
        foreach (var folder in Directory.EnumerateDirectories(Root, "*", new EnumerationOptions
                 { RecurseSubdirectories = true, AttributesToSkip = 0 }).ToList())
            if (new DirectoryInfo(folder).LinkTarget is not null) Directory.Delete(folder);
        foreach (var file in Directory.EnumerateFiles(Root, "*", new EnumerationOptions
                 { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Root, recursive: true);
    }

    /// <summary>フォルダのリンク。Windows では権限の要らないジャンクションで作る。</summary>
    public static void LinkFolder(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        using var process = Process.Start(new ProcessStartInfo("cmd.exe",
            $"/c mklink /J \"{link}\" \"{target}\"") { RedirectStandardOutput = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
