using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using CitadelBridge;
using Module.Agentrouter.SharedLogic;

namespace Module.Agentrouter.Features.Proxy;

/// <summary>
/// The Proxy tab owns explicit copy/import commands and presents the local pool.
/// </summary>
public partial class ProxyView : UserControl, IDisposable
{
    private readonly AgentProxyPool _pool;
    private readonly AgentProxyImportService _imports;
    private readonly ObservableCollection<ProxyPoolRow> _rows = [];
    private bool _disposed;

    internal ProxyView(AgentProxyPool pool, AgentProxyImportService? imports = null)
    {
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _imports = imports ?? new AgentProxyImportService(pool.Store);
        InitializeComponent();
        PoolTable.ItemsSource = _rows;
        Reload();
    }

    /// <summary>Refreshes local display only; tab activation never copies Citadel.</summary>
    internal void Reload()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _pool.Reload();

            _rows.Clear();
            foreach (var row in _pool.Rows)
            {
                _rows.Add(new ProxyPoolRow(row));
            }

            var healthy = _rows.Count(row => row.HealthState == ProxyHealthState.Healthy);
            var failed = _rows.Count(row => row.HealthState == ProxyHealthState.Unreachable);
            SummaryText.Text =
                $"Agent Router pool: {_rows.Count} proxies · {_pool.Rows.Count(row => row.IsCopied)} copied · "
                + $"{_pool.Rows.Count(row => row.IsManual)} manual · {healthy} healthy · {failed} failed";

            EmptyText.Visibility = _rows.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            SetStatus(_pool.CopiedAtUtc is { } copiedAt
                ? $"Last copied from Citadel: {copiedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
                : "Use Reload to copy Citadel Proxy, or Add proxy to save your own entries.");
        }
        catch (Exception ex)
        {
            SetStatus("Pool load failed: " + ex.Message);
        }
    }

    private async void ReloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        ReloadButton.IsEnabled = false;
        AddProxyButton.IsEnabled = false;
        try
        {
            var count = await Task.Run(_imports.CopyCitadelPool);
            if (_disposed) return;
            Reload();
            SetStatus($"Copied {count} proxies from Citadel. Manual entries were preserved.");
        }
        catch (Exception ex)
        {
            if (!_disposed) SetStatus("Reload failed: " + ex.Message);
        }
        finally
        {
            if (!_disposed)
            {
                ReloadButton.IsEnabled = true;
                AddProxyButton.IsEnabled = true;
            }
        }
    }

    private void AddProxyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_disposed) return;
        var dialog = new AddProxyDialog(_imports) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true && dialog.SavedResult is { } result)
        {
            Reload();
            SetStatus($"Saved {result.Added} manual proxies · {result.Duplicates} duplicates skipped.");
        }
    }

    private void SetStatus(string? message)
    {
        StatusText.Text = message ?? string.Empty;
        StatusText.Visibility = string.IsNullOrWhiteSpace(message)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
    }
}
