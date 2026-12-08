using System;
using System.IO;
using System.Windows.Forms;

namespace InvokersRu.ControlPanel;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        string? repository = FindRepository(AppContext.BaseDirectory);
        if (repository == null)
        {
            MessageBox.Show("Не нашёл папку проекта InvokersRu. Запускайте пульт из папки проекта (файл «Пульт InvokersRu.cmd»).",
                "InvokersRu — пульт", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        Application.Run(new MainForm(repository));
    }

    private static string? FindRepository(string start)
    {
        for (DirectoryInfo? directory = new(start); directory != null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AGENTS.md"))
                && File.Exists(Path.Combine(directory.FullName, "scripts", "translation-update", "Update-Translation.ps1")))
            {
                return directory.FullName;
            }
        }
        return null;
    }
}
