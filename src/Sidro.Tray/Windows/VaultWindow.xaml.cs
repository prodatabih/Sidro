using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Sidro.Tray.Services;
using Sidro.Vault;

namespace Sidro.Tray.Windows;

public partial class VaultWindow : Window
{
    private static readonly TimeSpan InactivityLockTimeout = TimeSpan.FromMinutes(10);

    private readonly VaultSession _session;
    private readonly SecureClipboardHelper _clipboard;
    private readonly Action _onVaultUnlockedAudit;
    private readonly DispatcherTimer _inactivityTimer;

    private string? _editingEntryId;
    private bool _secretVisible;
    private bool _syncingSecret;
    private bool _pendingNewEntryAfterUnlock;
    private bool _allowClose;
    private Func<string, Task>? _pendingConfirmAction;

    public VaultWindow(VaultSession session, SecureClipboardHelper clipboard, Action onVaultUnlockedAudit)
    {
        InitializeComponent();
        _session = session;
        _clipboard = clipboard;
        _onVaultUnlockedAudit = onVaultUnlockedAudit;

        _inactivityTimer = new DispatcherTimer { Interval = InactivityLockTimeout };
        _inactivityTimer.Tick += (_, _) => LockVault("Sef je automatski zaključan nakon 10 minuta neaktivnosti.");

        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    public async Task OpenAsync(bool focusNewEntry = false)
    {
        _pendingNewEntryAfterUnlock = focusNewEntry;
        Show();
        Activate();
        Topmost = true;
        Topmost = false;

        if (_session.IsUnlocked)
        {
            ShowUnlockedView();
            if (focusNewEntry)
                StartNewEntry();
            return;
        }

        var initialized = await _session.IsInitializedAsync();
        if (initialized)
        {
            ShowLockedView();
        }
        else
        {
            ShowSetupView();
        }
    }

    public void LockVault(string? reason = null)
    {
        _inactivityTimer.Stop();
        _session.Lock();
        _clipboard.ClearNowIfOwned();
        ClearSensitiveInputs();

        if (IsVisible)
        {
            ShowLockedView();
        }

        if (!string.IsNullOrWhiteSpace(reason))
            StatusFooterText.Text = reason;
    }

    public void ForceClose()
    {
        _allowClose = true;
        _inactivityTimer.Stop();
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _session.Lock();
        Close();
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.ConsoleDisconnect)
        {
            Dispatcher.Invoke(() => LockVault("Sef je zaključan (zaključavanje Windowsa)."));
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)
        {
            Dispatcher.Invoke(() => LockVault("Sef je zaključan (uspavljivanje računara)."));
        }
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private void Window_UserActivity(object sender, RoutedEventArgs e)
    {
        if (_session.IsUnlocked)
        {
            _inactivityTimer.Stop();
            _inactivityTimer.Start();
        }
    }

    private void ShowSetupView()
    {
        SetupView.Visibility = Visibility.Visible;
        LockedView.Visibility = Visibility.Collapsed;
        UnlockedView.Visibility = Visibility.Collapsed;
        UnlockedToolbar.Visibility = Visibility.Collapsed;
        HeaderStateBadge.Text = "Nije kreiran";
        CountFooterText.Text = string.Empty;
        SetupErrorText.Visibility = Visibility.Collapsed;
        SetupPasswordBox.Password = string.Empty;
        SetupConfirmBox.Password = string.Empty;
        SetupPasswordBox.Focus();
    }

    private void ShowLockedView()
    {
        SetupView.Visibility = Visibility.Collapsed;
        LockedView.Visibility = Visibility.Visible;
        UnlockedView.Visibility = Visibility.Collapsed;
        UnlockedToolbar.Visibility = Visibility.Collapsed;
        UnlockPanel.Visibility = Visibility.Visible;
        RecoveryPanel.Visibility = Visibility.Collapsed;
        HeaderStateBadge.Text = "Zaključan";
        CountFooterText.Text = string.Empty;
        UnlockErrorText.Visibility = Visibility.Collapsed;
        UnlockPasswordBox.Password = string.Empty;
        UnlockPasswordBox.Focus();
    }

    private void ShowUnlockedView()
    {
        SetupView.Visibility = Visibility.Collapsed;
        LockedView.Visibility = Visibility.Collapsed;
        UnlockedView.Visibility = Visibility.Visible;
        UnlockedToolbar.Visibility = Visibility.Visible;
        HeaderStateBadge.Text = $"Otključan (v{_session.KeyVersion})";
        _inactivityTimer.Stop();
        _inactivityTimer.Start();

        RefreshEntriesList();
        if (_pendingNewEntryAfterUnlock)
        {
            _pendingNewEntryAfterUnlock = false;
            StartNewEntry();
        }
        else if (EntriesListBox.Items.Count > 0 && EntriesListBox.SelectedIndex < 0)
        {
            EntriesListBox.SelectedIndex = 0;
        }
        else if (EntriesListBox.Items.Count == 0)
        {
            StartNewEntry();
        }
    }

    private void RefreshEntriesList()
    {
        var list = _session.Search(SearchBox.Text);
        var prevId = _editingEntryId;

        var rows = list.Select(e => new EntryRowVm(
            e.Id,
            e.Payload.Title,
            FormatKind(e.Payload.Kind),
            !string.IsNullOrWhiteSpace(e.Payload.Username) ? e.Payload.Username : e.Payload.Url)).ToList();

        EntriesListBox.ItemsSource = rows;
        CountFooterText.Text = $"{rows.Count} {(rows.Count == 1 ? "zapis" : "zapisa")}";

        if (prevId != null)
        {
            var match = rows.FirstOrDefault(r => r.Id == prevId);
            if (match != null) EntriesListBox.SelectedItem = match;
        }
    }

    private static string FormatKind(string kind) => kind switch
    {
        VaultKinds.Card => "Kartica",
        VaultKinds.Pin => "PIN",
        VaultKinds.Note => "Bilješka",
        _ => "Lozinka"
    };

    private void StartNewEntry()
    {
        _editingEntryId = null;
        EntriesListBox.SelectedItem = null;
        EditorHeading.Text = "Novi zapis";
        TitleInput.Text = string.Empty;
        KindCombo.SelectedIndex = 0;
        UsernameInput.Text = string.Empty;
        SetSecretValue(string.Empty);
        PinInput.Text = string.Empty;
        UrlInput.Text = string.Empty;
        NotesInput.Text = string.Empty;
        DeleteEntryBtn.Visibility = Visibility.Collapsed;
        TitleInput.Focus();
    }

    private void LoadEntryIntoEditor(VaultEntry entry)
    {
        _editingEntryId = entry.Id;
        EditorHeading.Text = entry.Payload.Title;
        TitleInput.Text = entry.Payload.Title;
        SelectKind(entry.Payload.Kind);
        UsernameInput.Text = entry.Payload.Username;
        SetSecretValue(entry.Payload.Secret);
        PinInput.Text = entry.Payload.Pin;
        UrlInput.Text = entry.Payload.Url;
        NotesInput.Text = entry.Payload.Notes;
        DeleteEntryBtn.Visibility = Visibility.Visible;
    }

    private void SelectKind(string kind)
    {
        for (var i = 0; i < KindCombo.Items.Count; i++)
        {
            if (KindCombo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), kind, StringComparison.OrdinalIgnoreCase))
            {
                KindCombo.SelectedIndex = i;
                return;
            }
        }
        KindCombo.SelectedIndex = 0;
    }

    private string GetSelectedKind() =>
        (KindCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? VaultKinds.Password;

    private string GetSecretValue() => _secretVisible ? SecretPlainTextBox.Text : SecretPasswordBox.Password;

    private void SetSecretValue(string value)
    {
        _syncingSecret = true;
        SecretPasswordBox.Password = value;
        SecretPlainTextBox.Text = value;
        _syncingSecret = false;
    }

    private void ClearSensitiveInputs()
    {
        _editingEntryId = null;
        EntriesListBox.ItemsSource = null;
        TitleInput.Text = string.Empty;
        UsernameInput.Text = string.Empty;
        SetSecretValue(string.Empty);
        PinInput.Text = string.Empty;
        UrlInput.Text = string.Empty;
        NotesInput.Text = string.Empty;
        SearchBox.Text = string.Empty;
        UnlockPasswordBox.Password = string.Empty;
        SetupPasswordBox.Password = string.Empty;
        SetupConfirmBox.Password = string.Empty;
        RecoveryKeyInput.Text = string.Empty;
        RecoveryNewPasswordBox.Password = string.Empty;
        RecoveryConfirmPasswordBox.Password = string.Empty;
    }

    // --- Setup & Unlock handlers ---

    private void SetupConfirmBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) CreateVault_Click(sender, e);
    }

    private async void CreateVault_Click(object sender, RoutedEventArgs e)
    {
        var pwd = SetupPasswordBox.Password;
        var confirm = SetupConfirmBox.Password;
        SetupErrorText.Visibility = Visibility.Collapsed;

        if (pwd.Length < 8)
        {
            ShowError(SetupErrorText, "Master lozinka mora imati najmanje 8 znakova.");
            return;
        }
        if (!string.Equals(pwd, confirm, StringComparison.Ordinal))
        {
            ShowError(SetupErrorText, "Lozinke se ne podudaraju.");
            return;
        }

        try
        {
            Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
            var rk = await Task.Run(() => _session.CreateVaultAsync(pwd));
            SetupPasswordBox.Password = string.Empty;
            SetupConfirmBox.Password = string.Empty;
            _onVaultUnlockedAudit();
            ShowUnlockedView();
            ShowRecoveryKeyModal(rk);
        }
        catch (Exception ex)
        {
            ShowError(SetupErrorText, ex.Message);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void UnlockPasswordBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) Unlock_Click(sender, e);
    }

    private async void Unlock_Click(object sender, RoutedEventArgs e)
    {
        var pwd = UnlockPasswordBox.Password;
        UnlockErrorText.Visibility = Visibility.Collapsed;

        if (string.IsNullOrEmpty(pwd))
        {
            ShowError(UnlockErrorText, "Unesi master lozinku.");
            return;
        }

        try
        {
            Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
            await Task.Run(() => _session.UnlockAsync(pwd));
            UnlockPasswordBox.Password = string.Empty;
            _onVaultUnlockedAudit();
            StatusFooterText.Text = "Sef je otključan.";
            ShowUnlockedView();
        }
        catch (CryptographicException)
        {
            ShowError(UnlockErrorText, "Pogrešna master lozinka.");
            UnlockPasswordBox.SelectAll();
            UnlockPasswordBox.Focus();
        }
        catch (Exception ex)
        {
            ShowError(UnlockErrorText, ex.Message);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void ShowRecoveryPanel_Click(object sender, RoutedEventArgs e)
    {
        UnlockPanel.Visibility = Visibility.Collapsed;
        RecoveryPanel.Visibility = Visibility.Visible;
        RecoveryErrorText.Visibility = Visibility.Collapsed;
        RecoveryKeyInput.Focus();
    }

    private void HideRecoveryPanel_Click(object sender, RoutedEventArgs e)
    {
        RecoveryPanel.Visibility = Visibility.Collapsed;
        UnlockPanel.Visibility = Visibility.Visible;
        UnlockPasswordBox.Focus();
    }

    private async void RecoverVault_Click(object sender, RoutedEventArgs e)
    {
        RecoveryErrorText.Visibility = Visibility.Collapsed;
        var rk = RecoveryKeyInput.Text.Trim();
        var newPwd = RecoveryNewPasswordBox.Password;
        var confirm = RecoveryConfirmPasswordBox.Password;

        if (newPwd.Length < 8)
        {
            ShowError(RecoveryErrorText, "Nova master lozinka mora imati najmanje 8 znakova.");
            return;
        }
        if (!string.Equals(newPwd, confirm, StringComparison.Ordinal))
        {
            ShowError(RecoveryErrorText, "Lozinke se ne podudaraju.");
            return;
        }

        try
        {
            Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
            await Task.Run(() => _session.RecoverWithRecoveryKeyAsync(rk, newPwd));
            RecoveryKeyInput.Text = string.Empty;
            RecoveryNewPasswordBox.Password = string.Empty;
            RecoveryConfirmPasswordBox.Password = string.Empty;
            _onVaultUnlockedAudit();
            StatusFooterText.Text = "Sef je oporavljen i nova master lozinka je postavljena.";
            ShowUnlockedView();
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            ShowError(RecoveryErrorText, "Ključ za oporavak nije ispravan.");
        }
        catch (Exception ex)
        {
            ShowError(RecoveryErrorText, ex.Message);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    // --- Unlocked CRUD & Tools ---

    private void Lock_Click(object sender, RoutedEventArgs e) => LockVault("Sef je zaključan.");
    private void NewEntry_Click(object sender, RoutedEventArgs e) => StartNewEntry();
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshEntriesList();

    private void EntriesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (EntriesListBox.SelectedItem is EntryRowVm row)
        {
            var entry = _session.Entries.FirstOrDefault(x => x.Id == row.Id);
            if (entry != null)
                LoadEntryIntoEditor(entry);
        }
    }

    private void SecretPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingSecret) return;
        _syncingSecret = true;
        SecretPlainTextBox.Text = SecretPasswordBox.Password;
        _syncingSecret = false;
    }

    private void SecretPlainTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingSecret) return;
        _syncingSecret = true;
        SecretPasswordBox.Password = SecretPlainTextBox.Text;
        _syncingSecret = false;
    }

    private void ToggleReveal_Click(object sender, RoutedEventArgs e)
    {
        _secretVisible = !_secretVisible;
        SecretPlainTextBox.Visibility = _secretVisible ? Visibility.Visible : Visibility.Collapsed;
        SecretPasswordBox.Visibility = _secretVisible ? Visibility.Collapsed : Visibility.Visible;
        ToggleRevealBtn.Content = _secretVisible ? "Sakrij" : "Prikaži";
    }

    private void GeneratePassword_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(GenLengthInput.Text, out var len)) len = 20;
        var generated = VaultCrypto.GeneratePassword(
            length: len,
            includeUpper: GenUpperCheck.IsChecked == true,
            includeLower: true,
            includeDigits: GenDigitsCheck.IsChecked == true,
            includeSymbols: GenSymbolsCheck.IsChecked == true);
        SetSecretValue(generated);
        StatusFooterText.Text = $"Generisana lozinka ({generated.Length} znakova).";
    }

    private void CopyUsername_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(UsernameInput.Text)) return;
        _clipboard.CopySecret(UsernameInput.Text);
        StatusFooterText.Text = "Korisničko ime kopirano (briše se za 30 s; isključeno iz Win+V).";
    }

    private void CopySecret_Click(object sender, RoutedEventArgs e)
    {
        var secret = GetSecretValue();
        if (string.IsNullOrEmpty(secret)) return;
        _clipboard.CopySecret(secret);
        StatusFooterText.Text = "Tajna kopirana (briše se za 30 s; isključeno iz Win+V i Cloud istorije).";
    }

    private void CopyPin_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(PinInput.Text)) return;
        _clipboard.CopySecret(PinInput.Text);
        StatusFooterText.Text = "PIN kopiran (briše se za 30 s; isključeno iz Win+V).";
    }

    private async void SaveEntry_Click(object sender, RoutedEventArgs e)
    {
        var title = TitleInput.Text.Trim();
        if (string.IsNullOrEmpty(title))
        {
            StatusFooterText.Text = "Unesi naslov zapisa prije snimanja.";
            TitleInput.Focus();
            return;
        }

        try
        {
            var payload = new VaultPayload(
                Title: title,
                Kind: GetSelectedKind(),
                Username: UsernameInput.Text.Trim(),
                Secret: GetSecretValue(),
                Pin: PinInput.Text.Trim(),
                Url: UrlInput.Text.Trim(),
                Notes: NotesInput.Text);

            var saved = await _session.SaveEntryAsync(_editingEntryId, payload);
            _editingEntryId = saved.Id;
            EditorHeading.Text = saved.Payload.Title;
            DeleteEntryBtn.Visibility = Visibility.Visible;
            RefreshEntriesList();
            StatusFooterText.Text = "Zapis je enkriptovan i sačuvan u Sef.";
        }
        catch (Exception ex)
        {
            StatusFooterText.Text = $"Greška pri snimanju: {ex.Message}";
        }
    }

    private async void DeleteEntry_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_editingEntryId)) return;

        var res = System.Windows.MessageBox.Show(
            "Obrisati ovaj zapis iz Sefa?",
            "Sidro Sef",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        await _session.DeleteEntryAsync(_editingEntryId);
        StatusFooterText.Text = "Zapis obrisan iz Sefa.";
        StartNewEntry();
        RefreshEntriesList();
    }

    // --- Modals: Recovery Key, Change Password, Rotate Key, Export/Import ---

    private void ShowRecoveryKeyModal(string rk)
    {
        HideAllModals();
        GeneratedRecoveryKeyBox.Text = rk;
        RecoverySavedCheck.IsChecked = false;
        RecoveryContinueBtn.IsEnabled = false;
        OverlayHost.Visibility = Visibility.Visible;
        RecoveryKeyModal.Visibility = Visibility.Visible;
    }

    private void CopyGeneratedRk_Click(object sender, RoutedEventArgs e)
    {
        _clipboard.CopySecret(GeneratedRecoveryKeyBox.Text);
        StatusFooterText.Text = "Ključ za oporavak kopiran (briše se za 30 s).";
    }

    private void RecoverySavedCheck_Changed(object sender, RoutedEventArgs e)
    {
        RecoveryContinueBtn.IsEnabled = RecoverySavedCheck.IsChecked == true;
    }

    private void CloseRecoveryModal_Click(object sender, RoutedEventArgs e)
    {
        GeneratedRecoveryKeyBox.Text = string.Empty;
        HideAllModals();
    }

    private void OpenChangePassword_Click(object sender, RoutedEventArgs e)
    {
        HideAllModals();
        ChangeCurrentPwdBox.Password = string.Empty;
        ChangeNewPwdBox.Password = string.Empty;
        ChangeConfirmPwdBox.Password = string.Empty;
        ChangePwdErrorText.Visibility = Visibility.Collapsed;
        OverlayHost.Visibility = Visibility.Visible;
        ChangePasswordModal.Visibility = Visibility.Visible;
        ChangeCurrentPwdBox.Focus();
    }

    private async void SubmitChangePassword_Click(object sender, RoutedEventArgs e)
    {
        ChangePwdErrorText.Visibility = Visibility.Collapsed;
        var cur = ChangeCurrentPwdBox.Password;
        var next = ChangeNewPwdBox.Password;
        var conf = ChangeConfirmPwdBox.Password;

        if (next.Length < 8)
        {
            ShowError(ChangePwdErrorText, "Nova lozinka mora imati najmanje 8 znakova.");
            return;
        }
        if (!string.Equals(next, conf, StringComparison.Ordinal))
        {
            ShowError(ChangePwdErrorText, "Nove lozinke se ne podudaraju.");
            return;
        }

        try
        {
            Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
            await Task.Run(() => _session.ChangeMasterPasswordAsync(cur, next));
            HideAllModals();
            StatusFooterText.Text = "Master lozinka je uspješno promijenjena.";
        }
        catch (CryptographicException)
        {
            ShowError(ChangePwdErrorText, "Trenutna master lozinka nije ispravna.");
        }
        catch (Exception ex)
        {
            ShowError(ChangePwdErrorText, ex.Message);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void OpenRotateKey_Click(object sender, RoutedEventArgs e)
    {
        OpenConfirmPasswordModal(
            "Rotacija ključa Sefa",
            "Generiše se novi ključ Sefa (VK) i novi ključ za oporavak (RK), a svi zapisi se ponovo enkriptuju. Unesi trenutnu master lozinku za potvrdu.",
            async pwd =>
            {
                var newRk = await Task.Run(() => _session.RotateVaultKeyAsync(pwd));
                HeaderStateBadge.Text = $"Otključan (v{_session.KeyVersion})";
                StatusFooterText.Text = $"Ključ Sefa rotiran na verziju v{_session.KeyVersion}.";
                ShowRecoveryKeyModal(newRk);
            });
    }

    private async void ExportEncrypted_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Izvoz enkriptovanog Sefa",
            Filter = "Sidro Sef (*.sidrovault)|*.sidrovault",
            FileName = $"sidro-sef-{DateTime.Now:yyyy-MM-dd}.sidrovault"
        };
        if (dlg.ShowDialog(this) != true) return;

        var json = await _session.ExportEncryptedAsync();
        await File.WriteAllTextAsync(dlg.FileName, json);
        StatusFooterText.Text = $"Enkriptovani Sef sačuvan u: {Path.GetFileName(dlg.FileName)}";
    }

    private void OpenCsvExport_Click(object sender, RoutedEventArgs e)
    {
        OpenConfirmPasswordModal(
            "Čitljivi CSV izvoz",
            "UPOZORENJE: CSV fajl NIJE enkriptovan! Unesi master lozinku za potvrdu prije izvoza.",
            async pwd =>
            {
                var csv = await Task.Run(() => _session.ExportCsvAsync(pwd));
                HideAllModals();
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "Izvoz Sefa u CSV (neenkriptovano)",
                    Filter = "CSV fajl (*.csv)|*.csv",
                    FileName = $"sidro-sef-plaintext-{DateTime.Now:yyyy-MM-dd}.csv"
                };
                if (dlg.ShowDialog(this) == true)
                {
                    await File.WriteAllTextAsync(dlg.FileName, csv);
                    StatusFooterText.Text = $"CSV izvoz sačuvan: {Path.GetFileName(dlg.FileName)} (obriši nakon upotrebe!).";
                }
            });
    }

    private void ImportEncrypted_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Uvoz enkriptovanog Sefa (.sidrovault)",
            Filter = "Sidro Sef (*.sidrovault)|*.sidrovault|JSON (*.json)|*.json"
        };
        if (dlg.ShowDialog(this) != true) return;

        var filePath = dlg.FileName;
        OpenConfirmPasswordModal(
            "Uvoz Sefa",
            $"Unesi master lozinku za fajl '{Path.GetFileName(filePath)}'. Ovo će zamijeniti lokalni Sef uvezenim podacima.",
            async pwd =>
            {
                var json = await File.ReadAllTextAsync(filePath);
                var count = await Task.Run(() => _session.ImportEncryptedAsync(json, pwd));
                HideAllModals();
                _onVaultUnlockedAudit();
                StatusFooterText.Text = $"Uvezeno {count} zapisa iz .sidrovault fajla.";
                ShowUnlockedView();
            });
    }

    private void OpenConfirmPasswordModal(string title, string description, Func<string, Task> onConfirmed)
    {
        HideAllModals();
        _pendingConfirmAction = onConfirmed;
        ConfirmModalTitle.Text = title;
        ConfirmModalDesc.Text = description;
        ConfirmModalPwdBox.Password = string.Empty;
        ConfirmModalErrorText.Visibility = Visibility.Collapsed;
        OverlayHost.Visibility = Visibility.Visible;
        ConfirmPasswordModal.Visibility = Visibility.Visible;
        ConfirmModalPwdBox.Focus();
    }

    private void ConfirmModalPwdBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter) SubmitConfirmPassword_Click(sender, e);
    }

    private async void SubmitConfirmPassword_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingConfirmAction == null) return;
        ConfirmModalErrorText.Visibility = Visibility.Collapsed;
        var pwd = ConfirmModalPwdBox.Password;

        try
        {
            Mouse.OverrideCursor = System.Windows.Input.Cursors.Wait;
            await _pendingConfirmAction(pwd);
            ConfirmModalPwdBox.Password = string.Empty;
        }
        catch (CryptographicException)
        {
            ShowError(ConfirmModalErrorText, "Pogrešna master lozinka.");
        }
        catch (Exception ex)
        {
            ShowError(ConfirmModalErrorText, ex.Message);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }
    }

    private void CloseAllModals_Click(object sender, RoutedEventArgs e) => HideAllModals();

    private void HideAllModals()
    {
        OverlayHost.Visibility = Visibility.Collapsed;
        RecoveryKeyModal.Visibility = Visibility.Collapsed;
        ChangePasswordModal.Visibility = Visibility.Collapsed;
        ConfirmPasswordModal.Visibility = Visibility.Collapsed;
        _pendingConfirmAction = null;
        ChangeCurrentPwdBox.Password = string.Empty;
        ChangeNewPwdBox.Password = string.Empty;
        ChangeConfirmPwdBox.Password = string.Empty;
        ConfirmModalPwdBox.Password = string.Empty;
    }

    private static void ShowError(TextBlock target, string message)
    {
        target.Text = message;
        target.Visibility = Visibility.Visible;
    }

    private sealed record EntryRowVm(string Id, string Title, string KindLabel, string Subtitle);
}
