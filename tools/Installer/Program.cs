using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Prometheus.Setup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--instalar-local", var source, var destination, var report])
            return InstallFromCommand(destination, source, report);
        if (args is ["--instalar", var onlineDestination, var onlineReport])
            return InstallFromCommand(onlineDestination, null, onlineReport);

        ApplicationConfiguration.Initialize();
        Application.Run(new SetupForm());
        return 0;
    }

    private static int InstallFromCommand(string destination, string? source, string report)
    {
        try
        {
            var path = InstallPackage.InstallAsync(destination, source,
                status: null, CancellationToken.None).GetAwaiter().GetResult();
            File.WriteAllText(report, path);
            return 0;
        }
        catch (Exception error)
        {
            File.WriteAllText(report, error.Message);
            return 1;
        }
    }
}

internal sealed class SetupForm : Form
{
    private readonly TextBox _destination = new() { Width = 475, Text = InstallPackage.DefaultParent };
    private readonly Label _status = new() { AutoSize = false, Width = 564, Height = 48 };
    private readonly ProgressBar _progress = new() { Width = 564, Visible = false, Style = ProgressBarStyle.Marquee };
    private readonly Button _install = new() { Text = "Instalar", AutoSize = true };
    private readonly Button _close = new() { Text = "Cerrar", AutoSize = true };
    private readonly Button _open = new() { Text = "Abrir Prometheus", AutoSize = true, Visible = false };
    private readonly FlowLayoutPanel _paths = new() { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
    private CancellationTokenSource? _pending;
    private string? _installedPath;

    internal SetupForm()
    {
        Text = $"Instalar Prometheus {InstallPackage.Data.Version}";
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);

        var layout = new FlowLayoutPanel {
            Padding = new Padding(20), FlowDirection = FlowDirection.TopDown,
            AutoSize = true, WrapContents = false, Dock = DockStyle.Fill
        };
        layout.Controls.Add(new Label { Text = $"Prometheus {InstallPackage.Data.Version}", AutoSize = true,
            Font = new Font(Font.FontFamily, 19, FontStyle.Bold), Margin = new Padding(0, 0, 0, 8) });
        layout.Controls.Add(new Label {
            Text = "Instala Prometheus y descarga desde GitHub los componentes de SAM, Whisper y yt-dlp. Necesitas conexión a internet durante la instalación.",
            MaximumSize = new Size(565, 0), AutoSize = true, Margin = new Padding(0, 0, 0, 12)
        });
        AddPath("Carpeta de instalación", _destination);
        layout.Controls.Add(_paths);
        layout.Controls.Add(_status);
        layout.Controls.Add(_progress);
        var actions = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        actions.Controls.Add(_install);
        actions.Controls.Add(_open);
        actions.Controls.Add(_close);
        layout.Controls.Add(actions);
        Controls.Add(layout);

        AcceptButton = _install;
        CancelButton = _close;
        _install.Click += async (_, _) => await InstallAsync();
        _open.Click += (_, _) => OpenApplication();
        _close.Click += (_, _) => Close();
        FormClosing += (_, args) =>
        {
            if (_pending == null) return;
            args.Cancel = true;
            _close.Enabled = false;
            _status.Text = "Cancelando…";
            _pending.Cancel();
        };
    }

    private void AddPath(string label, TextBox path)
    {
        _paths.Controls.Add(new Label { Text = label, AutoSize = true });
        var row = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight };
        var browse = new Button { Text = "Examinar…", AutoSize = true };
        browse.Click += (_, _) =>
        {
            using var picker = new FolderBrowserDialog { InitialDirectory = path.Text, Description = label };
            if (picker.ShowDialog(this) == DialogResult.OK) path.Text = picker.SelectedPath;
        };
        row.Controls.Add(path);
        row.Controls.Add(browse);
        _paths.Controls.Add(row);
    }

    private async Task InstallAsync()
    {
        var parent = _destination.Text;
        using var operation = new CancellationTokenSource();
        _pending = operation;
        _paths.Enabled = false;
        _install.Enabled = false;
        _progress.Visible = true;
        _close.Text = "Cancelar";
        _status.Text = "Preparando la instalación…";
        var updates = new Progress<string>(text => { if (!operation.IsCancellationRequested) _status.Text = text; });
        try
        {
            _installedPath = await Task.Run(() =>
                InstallPackage.InstallAsync(parent, localDelivery: null, updates, operation.Token), operation.Token);
            _status.Text = $"Instalado en {_installedPath}";
            _open.Visible = true;
            AcceptButton = _open;
            try { AddStartMenuShortcut(_installedPath); }
            catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException)
            { _status.Text += "\nPuedes abrir Prometheus desde esta ventana."; }
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            _status.Text = "Instalación cancelada.";
        }
        catch (Exception error)
        {
            _status.Text = error.Message;
        }
        finally
        {
            _pending = null;
            _progress.Visible = false;
            _paths.Enabled = _installedPath == null;
            _install.Visible = _installedPath == null;
            _install.Enabled = _installedPath == null;
            _close.Enabled = true;
            _close.Text = "Cerrar";
        }
    }

    private static void AddStartMenuShortcut(string folder)
    {
        var program = Path.Combine(folder, "Prometheus.Client.exe");
        var link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            $"Prometheus {InstallPackage.Data.Version}.lnk");
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return;
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic? shortcut = null;
        try
        {
            shortcut = shell.CreateShortcut(link);
            shortcut.TargetPath = program;
            shortcut.WorkingDirectory = folder;
            shortcut.IconLocation = program;
            shortcut.Save();
        }
        finally
        {
            if (shortcut != null) Marshal.ReleaseComObject(shortcut);
            Marshal.ReleaseComObject(shell);
        }
    }

    private void OpenApplication()
    {
        if (_installedPath == null) return;
        try
        {
            using var vc = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64");
            if (vc?.GetValue("Installed") is not 1)
            {
                if (MessageBox.Show(this,
                        "Este equipo puede necesitar Microsoft Visual C++ x64. ¿Quieres abrir el instalador de Microsoft ahora?",
                        Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    Process.Start(new ProcessStartInfo(Path.Combine(_installedPath, "Prerequisitos", "vc_redist.x64.exe"))
                    { UseShellExecute = true });
                    _status.Text = "Cuando termine el instalador de Microsoft, pulsa Abrir Prometheus de nuevo.";
                    return;
                }
            }
            Process.Start(new ProcessStartInfo(Path.Combine(_installedPath, "Prometheus.Client.exe"))
            { WorkingDirectory = _installedPath, UseShellExecute = true });
            Close();
        }
        catch (Exception error)
        {
            _status.Text = error.Message;
        }
    }
}
