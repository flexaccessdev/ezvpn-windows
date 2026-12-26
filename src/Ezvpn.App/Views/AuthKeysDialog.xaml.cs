using System.Collections.ObjectModel;
using Ezvpn.Core;
using Ezvpn.Core.Interop;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;
using VirtualKey = Windows.System.VirtualKey;

namespace Ezvpn.App.Views;

/// <summary>
/// The auth-key manager: the app's shared, named ML-DSA-87 keys, with generate,
/// import (paste a secret from another device), rename, copy and delete — the
/// Windows counterpart of the Apple/Android "Keys" screen.
///
/// Public key IDs (<c>mldsa87-id:…</c>, what the server's
/// authorized_clients file lists) show whole and unmasked — they are not secrets;
/// secrets never render — copying one goes straight to the clipboard, behind a
/// confirmation. Renaming and the confirmations are flyouts because WinUI allows
/// only one <see cref="ContentDialog"/> open at a time, so the nested prompts
/// the other platforms use are not available here.
/// </summary>
public sealed partial class AuthKeysDialog : ContentDialog
{
    private readonly AuthKeyStore _store;

    /// <summary>
    /// The row button whose flyout is open; its Tag carries the key id. Captured
    /// when the flyout opens rather than bound inside it, because flyout content
    /// is hosted outside the row's visual tree and does not reliably inherit its
    /// DataContext.
    /// </summary>
    private Button? _flyoutButton;

    // Whether the message bar is showing a failed copy (cleared by the next good one).
    private bool _showingCopyError;

    public AuthKeysDialog(AuthKeyStore store)
    {
        InitializeComponent();
        _store = store;
        KeyList.ItemsSource = Keys;
        Rebuild();

        // A store that wasn't read in full shows an empty or partial list but
        // refuses every write, so say why up front rather than at the first
        // failed add.
        if (_store.LoadError is not null)
        {
            ShowError(_store.LoadError);
        }
    }

    /// <summary>The keys on screen; rebuilt wholesale after every mutation.</summary>
    private ObservableCollection<AuthKeyStore.Key> Keys { get; } = new();

    /// <summary>Whether the add form takes a pasted secret rather than generating one.</summary>
    private bool EntersExistingKey => NewKeySource.SelectedIndex == 1;

    private void Rebuild()
    {
        Keys.Clear();
        foreach (var key in _store.Keys)
        {
            Keys.Add(key);
        }

        var empty = Keys.Count == 0;
        // An empty list that wasn't read in full may well have keys stored.
        EmptyText.Visibility = empty && _store.LoadError is null ? Visibility.Visible : Visibility.Collapsed;
        KeyList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    // With no keys, adding one is the only thing to do here.
    private void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        if (Keys.Count == 0)
        {
            NewNameBox.Focus(FocusState.Programmatic);
        }
    }

    // --- Adding a key -----------------------------------------------------------

    // Also raised while the XAML is still loading, before the controls declared
    // after the choice exist; they start out matching its default.
    private void OnNewKeySourceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ExistingKeyPanel is null || AddKeyButton is null)
        {
            return;
        }
        ExistingKeyPanel.Visibility = EntersExistingKey ? Visibility.Visible : Visibility.Collapsed;
        AddKeyButton.Content = EntersExistingKey ? "Add key" : "Generate key";
    }

    private void OnNewKeyKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (IsEnterPress(args))
        {
            args.Handled = true;
            AddKey();
        }
    }

    private void OnAddKey(object sender, RoutedEventArgs args) => AddKey();

    private void AddKey()
    {
        string secret;
        if (EntersExistingKey)
        {
            secret = NewSecretBox.Password;
            if (string.IsNullOrWhiteSpace(secret))
            {
                ShowError("Enter the secret key (mldsa87-sec:…), or choose to generate a new key.");
                NewSecretBox.Focus(FocusState.Programmatic);
                return;
            }
        }
        else
        {
            var generated = AuthKey.Generate();
            if (generated is null)
            {
                ShowError("Key generation failed.");
                return;
            }
            secret = generated.SecretKey;
        }

        var error = _store.Add(NewNameBox.Text, secret, out var added);
        if (error is not null)
        {
            ShowError(error);
            if (string.IsNullOrWhiteSpace(NewNameBox.Text))
            {
                NewNameBox.Focus(FocusState.Programmatic);
            }
            return;
        }

        NewNameBox.Text = "";
        NewSecretBox.Password = "";
        NewKeySource.SelectedIndex = 0;
        Rebuild();
        ShowMessage(InfoBarSeverity.Success, $"Added “{added!.Name}”",
            "Copy its public key ID and add it to the server's authorized_clients file.");
        // The new row can be scrolled out of view: the list is sorted by name.
        // It has no container until the next layout pass.
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            (KeyList.ContainerFromItem(added) as UIElement)?.StartBringIntoView());
    }

    // --- Row actions ------------------------------------------------------------

    private void OnCopyPublicKeyId(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: string id } button || _store.Find(id) is not { } key)
        {
            return;
        }
        if (CopyFeedback.CopyAndFlash(button, key.PublicKeyId) is { } copyError)
        {
            ShowCopyError(copyError);
            return;
        }
        ClearCopyError();
    }

    /// <summary>Remember which row's flyout is being shown.</summary>
    private void OnKeyFlyoutOpening(object? sender, object args) =>
        _flyoutButton = (sender as FlyoutBase)?.Target as Button;

    private void OnRenameFlyoutOpening(object? sender, object args)
    {
        OnKeyFlyoutOpening(sender, args);
        if (sender is Flyout { Content: Panel panel })
        {
            var box = panel.Children.OfType<TextBox>().Single();
            box.Text = _store.Find(_flyoutButton?.Tag as string)?.Name ?? "";
            box.SelectAll();
            panel.Children.OfType<TextBlock>().Single().Visibility = Visibility.Collapsed;
        }
    }

    private void OnRenameKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (IsEnterPress(args))
        {
            args.Handled = true;
            OnRename(sender, args);
        }
    }

    /// <summary>
    /// Rename the key to what the flyout's box says (from its button, or Enter in
    /// the box). A refused name keeps the flyout open, with the reason in it.
    /// </summary>
    private void OnRename(object sender, RoutedEventArgs args)
    {
        if ((sender as FrameworkElement)?.Parent is not Panel panel
            || _flyoutButton?.Tag is not string id)
        {
            return;
        }

        var box = panel.Children.OfType<TextBox>().Single();
        if (_store.Rename(id, box.Text) is { } error)
        {
            var reason = panel.Children.OfType<TextBlock>().Single();
            reason.Text = error;
            reason.Visibility = Visibility.Visible;
            box.Focus(FocusState.Programmatic);
            return;
        }
        CloseFlyout(sender);
        MessageBar.IsOpen = false;
        Rebuild();
    }

    /// <summary>
    /// Copy a secret key. Unlike the public key ID it is kept out of clipboard
    /// history (Win+V) and off the Cloud Clipboard, so the most sensitive thing
    /// the app holds isn't left sitting in a history pane or synced to the user's
    /// other machines. The Apple app's expiring pasteboard copy is the same idea;
    /// Windows has no expiry, so this is the closest equivalent.
    /// </summary>
    private void OnCopySecretKey(object sender, RoutedEventArgs args)
    {
        CloseFlyout(sender);
        if (FlyoutKey() is not { } key)
        {
            return;
        }
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(key.Secret);
            // Unlike SetContent, this reports a failure by returning false.
            if (!Clipboard.SetContentWithOptions(
                    package,
                    new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
            {
                ShowCopyError();
                return;
            }
        }
        catch (Exception ex)
        {
            // The clipboard can be held by another process; that is not worth
            // taking the dialog down for.
            ShowCopyError(CopyFeedback.Describe(ex));
            return;
        }
        CopyFeedback.Flash(_flyoutButton);
        ClearCopyError();
    }

    private void OnDeleteKey(object sender, RoutedEventArgs args)
    {
        CloseFlyout(sender);
        if (FlyoutKey() is not { } key)
        {
            return;
        }

        var error = _store.Delete(key.Id);
        if (error is not null)
        {
            ShowError(error);
            return;
        }
        // Whatever it said may have been about the key that is now gone.
        MessageBar.IsOpen = false;
        Rebuild();
    }

    /// <summary>
    /// The key the open flyout belongs to. Says so rather than doing nothing if
    /// the flyout could not be tied back to a row.
    /// </summary>
    private AuthKeyStore.Key? FlyoutKey()
    {
        var key = _store.Find(_flyoutButton?.Tag as string);
        if (key is null)
        {
            ShowError("That key is no longer in the list.");
        }
        return key;
    }

    /// <summary>
    /// Dismiss the flyout the given element sits in. Only that flyout's own popup
    /// is closed — the dialog itself is hosted in a popup too.
    /// </summary>
    private static void CloseFlyout(object sender)
    {
        for (DependencyObject? node = sender as DependencyObject;
             node is not null;
             node = VisualTreeHelper.GetParent(node))
        {
            if (node is FlyoutPresenter { Parent: Popup popup })
            {
                popup.IsOpen = false;
                return;
            }
        }
    }

    /// <summary>Enter going down, not repeating while held.</summary>
    private static bool IsEnterPress(KeyRoutedEventArgs args) =>
        args.Key == VirtualKey.Enter && !args.KeyStatus.WasKeyDown;

    // --- Messages ---------------------------------------------------------------

    private void ShowCopyError(string? reason = null)
    {
        ShowError("Couldn't copy to the clipboard. Another app may be using it. Try again." +
            (reason is null ? "" : $" ({reason})"));
        _showingCopyError = true;
    }

    /// <summary>Close a failed copy's message, and only that, once a copy succeeds.</summary>
    private void ClearCopyError()
    {
        if (_showingCopyError)
        {
            MessageBar.IsOpen = false;
            _showingCopyError = false;
        }
    }

    private void ShowError(string message) =>
        ShowMessage(InfoBarSeverity.Error, "Can't do that", message);

    private void ShowMessage(InfoBarSeverity severity, string title, string message)
    {
        _showingCopyError = false;
        MessageBar.Severity = severity;
        MessageBar.Title = title;
        MessageBar.Message = message;
        MessageBar.IsOpen = true;
    }
}
