using System.Windows;
using System.Windows.Controls;
using LitSSHmcp.App.ViewModels;

namespace LitSSHmcp.App.Views;

public partial class ConfigTransferView : UserControl
{
    public ConfigTransferView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
        => (DataContext as ConfigTransferViewModel)?.StartTicker();

    private void OnUnloaded(object sender, RoutedEventArgs e)
        => (DataContext as ConfigTransferViewModel)?.StopTicker();
}
