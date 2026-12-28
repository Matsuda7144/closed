namespace Closed.Windows;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
            MessageBox.Show(
                $"予期しないエラーが発生しました:\n{e.Exception}",
                "closed",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);

        try
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm());
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"起動に失敗しました:\n{ex}",
                "closed",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }
}
