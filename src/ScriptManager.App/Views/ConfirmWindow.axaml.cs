using ScriptManager.App.ViewModels;
using ScriptManager.Core.Localization;
using Avalonia.Controls;
using Avalonia.Input;

namespace ScriptManager.App.Views;

public enum ClosePromptResult
{
    Cancel,
    MinimizeToTray,
    Exit
}

public sealed record ClosePromptSelection(ClosePromptResult Result, bool DontAskAgain);

/// <summary>Modal confirmation or single-button alert. <c>ShowDialog&lt;bool&gt;</c> returns true when confirmed.</summary>
public partial class ConfirmWindow : Window
{
    public ConfirmWindow()
    {
        InitializeComponent();
        HeaderBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };
    }

    public ConfirmWindow(string title, string message, string confirmText, bool showCancel = true) : this()
    {
        Title = title;
        HeaderText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmText;
        ConfirmButton.IsDefault = !showCancel;
        ConfirmButton.Click += (_, _) => Close(true);
        CancelButton.IsVisible = showCancel;
        CancelButton.Click += (_, _) => Close(false);
        CloseButton.Click += (_, _) => Close(false);
    }

    public static Task<RemovalChoice> ShowRemovalAsync(Window owner, string title, string message)
    {
        var window = new ConfirmWindow { Title = title };
        window.HeaderText.Text = title;
        window.MessageText.Text = message;
        window.CancelButton.Click += (_, _) => window.Close(RemovalChoice.Cancel);
        window.CloseButton.Click += (_, _) => window.Close(RemovalChoice.Cancel);
        window.SecondaryButton.Content = Loc.Get("Scripts_DeleteFiles") + "…";
        window.SecondaryButton.IsVisible = true;
        window.SecondaryButton.Click += (_, _) => window.Close(RemovalChoice.DeleteFiles);
        window.ConfirmButton.Content = Loc.Get("Scripts_KeepFiles");
        window.ConfirmButton.IsDefault = true;
        window.ConfirmButton.Click += (_, _) => window.Close(RemovalChoice.KeepFiles);
        return window.ShowDialog<RemovalChoice>(owner);
    }

    public static async Task<ClosePromptSelection> ShowClosePromptAsync(
        Window owner,
        string title,
        string message,
        string minimizeText,
        string exitText,
        string dontAskAgainText)
    {
        var window = new ConfirmWindow
        {
            Title = title
        };
        window.HeaderText.Text = title;
        window.MessageText.Text = message;

        window.DontAskAgainCheckBox.Content = dontAskAgainText;
        window.DontAskAgainCheckBox.IsVisible = true;

        var cancelSelection = new ClosePromptSelection(ClosePromptResult.Cancel, false);
        window.CancelButton.IsVisible = true;
        window.CancelButton.Click += (_, _) => window.Close(cancelSelection);
        window.CloseButton.Click += (_, _) => window.Close(cancelSelection);

        window.SecondaryButton.Content = minimizeText;
        window.SecondaryButton.IsVisible = true;
        window.SecondaryButton.Click += (_, _) =>
            window.Close(new ClosePromptSelection(ClosePromptResult.MinimizeToTray, window.DontAskAgainCheckBox.IsChecked == true));

        window.ConfirmButton.Content = exitText;
        window.ConfirmButton.IsDefault = true;
        window.ConfirmButton.Click += (_, _) =>
            window.Close(new ClosePromptSelection(ClosePromptResult.Exit, window.DontAskAgainCheckBox.IsChecked == true));

        return await window.ShowDialog<ClosePromptSelection?>(owner) ?? cancelSelection;
    }
}
