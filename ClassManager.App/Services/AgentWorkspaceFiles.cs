using System.IO;

namespace ClassManager.App.Services;

public static class AgentWorkspaceFiles
{
    public static IEnumerable<string> Enumerate(string root)
    {
        var pending = new Stack<string>(); pending.Push(root);
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var visited = 0;
        while (pending.Count > 0 && visited++ < 10000)
        {
            var folder = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(folder, "*", options)) yield return file;
            foreach (var dir in Directory.EnumerateDirectories(folder, "*", options))
                if (Path.GetFileName(dir) is not ("_tools" or ".git" or "__pycache__" or "node_modules")) pending.Push(dir);
        }
    }
}
