using Avalonia.Controls;

namespace TrailMateCenter.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Closed += (_, _) =>
        {
            if (DataContext is TrailMateCenter.ViewModels.MainWindowViewModel vm)
            {
                vm.Weave.CancelCommand.Execute(null);
                vm.Fleet.CloseWorkspace();
            }
        };
        bool drained = false, closing = false;
        Closing += async (_, args) =>
        {
            if (DataContext is not TrailMateCenter.ViewModels.MainWindowViewModel vm) return;
            if (vm.Firmware.Writing || closing) { args.Cancel = true; return; }
            if (drained || (!vm.Fleet.Busy && vm.Fleet.Devices.Count == 0)) return;
            args.Cancel = true;
            closing = true;
            IsEnabled = false;
            try
            {
                await vm.Fleet.DisposeAsync();
                drained = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(Close);
            }
            catch (Exception ex) { vm.Fleet.Notice = ex.Message; }
            finally { closing = false; IsEnabled = true; }
        };
    }
}
