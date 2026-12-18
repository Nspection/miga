using MIGA_Agent.Services;
using System.ComponentModel;
using System.ServiceProcess;

namespace MIGA_Agent.ViewModels;

public partial class MainViewModel
{
    private WindowsServiceControl.Snapshot _windowsService;
    public bool WindowsServiceEnabled => _windowsService.Running;
    public bool CanChangeWindowsService => !_serviceTransitionInProgress && _windowsService.CanChange;
    public string WindowsServiceDetails => WindowsServiceText + " · " + _windowsService.Description;

    private void PublishWindowsService(WindowsServiceControl.Snapshot state)
    {
        _windowsService = state;
        OnPropertyChanged(nameof(WindowsServiceEnabled));
        OnPropertyChanged(nameof(CanChangeWindowsService));
        OnPropertyChanged(nameof(WindowsServiceDetails));
        ApplyConfigurationCommand.NotifyCanExecuteChanged();
    }

    internal async Task ToggleWindowsServiceAsync()
    {
        if (_localService is not LocalServiceManager manager || !CanChangeWindowsService) return;
        if (IsBusyForUpdate || _homeBusy)
        {
            _dialogService.ShowInfo("Дождитесь завершения текущей операции.");
            return;
        }
        var before = _windowsService;
        bool enable = !before.Running;
        if (enable && ServiceStartBlockReason is { } reason)
        {
            _dialogService.ShowError(reason);
            return;
        }
        string prompt = enable
            ? "Служба MigaClient запустится сейчас и будет запускаться вместе с Windows. VPN подключается отдельно."
            : "Активное подключение VPN прервётся. Служба MigaClient остановится, автозапуск отключится. Для повторного включения понадобятся права администратора.";
        if (!_dialogService.ShowYesNo(prompt + "\n\nWindows может запросить разрешение администратора.",
                enable ? "Включить службу MigaClient?" : "Отключить службу MigaClient?")) return;
        if (IsBusyForUpdate || _homeBusy || _windowsService != before) return;

        _serviceTransitionInProgress = true;
        ++_serviceStatusRequest;
        NotifyHomeStatus();
        OnPropertyChanged(nameof(CanChangeWindowsService));
        ApplyConfigurationCommand.NotifyCanExecuteChanged();
        string? error = null;
        try
        {
            if (await Task.Run(() => WindowsServiceControl.Read(manager)) != before)
                error = "Состояние службы изменилось. Проверьте его и повторите действие.";
            else
                await WindowsServiceControl.RequestAsync(enable);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            error = "Запрос прав администратора отменён.";
        }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            await UpdateServiceStatusAsync(reportError: false);
            _serviceTransitionInProgress = false;
            NotifyHomeStatus();
            OnPropertyChanged(nameof(CanChangeWindowsService));
            ApplyConfigurationCommand.NotifyCanExecuteChanged();
        }
        if (error != null) _dialogService.ShowError(error, "Служба MigaClient");
        else if (!_windowsService.Matches(enable))
            _dialogService.ShowError("Windows не подтвердила состояние службы и автозапуска.");
        else _dialogService.ShowInfo(enable ? "Служба и автозапуск включены." : "Служба и автозапуск отключены.");
    }
}
