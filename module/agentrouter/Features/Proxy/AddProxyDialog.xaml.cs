using System.Windows;
using System.Windows.Input;
using Citadel.Setting.Components;

namespace Module.Agentrouter.Features.Proxy;

/// <summary>Owns the unsaved paste draft; all import rules stay in the feature service.</summary>
public sealed partial class AddProxyDialog : SettingDialog
{
    private readonly AgentProxyImportService _imports;
    private bool _saving;

    internal AddProxyDialog(AgentProxyImportService imports)
    {
        _imports = imports;
        InitializeComponent();
        ProxyInput.TextChanged += DraftChanged;
        Loaded += (_, _) => ProxyInput.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        Closing += (_, args) => args.Cancel = _saving;
        Closed += (_, _) => ProxyInput.TextChanged -= DraftChanged;
    }

    internal ProxyImportResult? SavedResult { get; private set; }

    private void DraftChanged(string text)
    {
        SaveButton.IsEnabled = !_saving && !string.IsNullOrWhiteSpace(text);
        ValidationText.Visibility = Visibility.Collapsed;
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || string.IsNullOrWhiteSpace(ProxyInput.Text)) return;
        _saving = true;
        SaveButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        ProxyInput.IsEnabled = false;
        var draft = ProxyInput.Text;
        try
        {
            SavedResult = await Task.Run(() => _imports.AddFromPaste(draft));
            _saving = false;
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ValidationText.Text = ex.Message;
            ValidationText.Visibility = Visibility.Visible;
        }
        finally
        {
            _saving = false;
            CancelButton.IsEnabled = true;
            ProxyInput.IsEnabled = true;
            SaveButton.IsEnabled = !string.IsNullOrWhiteSpace(ProxyInput.Text);
        }
    }
}
