using System.Collections.ObjectModel;
using System.Globalization;
using Gizlet.Core.Library;
using Gizlet.Core.Profiles;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Gizlet.Launcher.Pages;

/// <summary>WinUI reorders the draft directly. Only the primary button writes it to the profile.</summary>
static class FavoriteOrderDialog
{
    public static async Task ShowAsync(XamlRoot root, Services.Launcher launcher, IReadOnlyDictionary<string, InstalledApp> installed)
    {
        var profileId = launcher.Profile.Id;
        var settings = launcher.Settings;
        var draft = new ObservableCollection<object>();
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.None,
            CanDragItems = true,
            CanReorderItems = true,
            AllowDrop = true,
            MaxHeight = Math.Clamp(root.Size.Height - 260, 160, 440),
            ItemsSource = draft,
        };
        Ui.AutomationName(list, S.Favorites);
        foreach (var id in settings.EditableFavorites(installed.ContainsKey))
            draft.Add(new Row(id, installed.GetValueOrDefault(id), settings.StoreFavorites.GetValueOrDefault(id), Move));
        if (draft.Count < 2) return;

        void UpdatePositions()
        {
            for (var i = 0; i < draft.Count; i++) ((Row)draft[i]).SetPosition(i, draft.Count);
        }
        UpdatePositions();
        draft.CollectionChanged += (_, _) => UpdatePositions();

        void Move(Row row, int? delta, Button button)
        {
            var from = draft.IndexOf(row);
            var to = delta is null ? 0 : from + delta.Value;
            if (from < 0 || from == to || to < 0 || to >= draft.Count) return;
            draft.Move(from, to);
            list.ScrollIntoView(row);
            list.DispatcherQueue.TryEnqueue(() =>
            {
                if (button.IsEnabled) button.Focus(FocusState.Programmatic);
                else row.Focus(FocusState.Programmatic);
            });
        }

        var error = Ui.InfoBar(closable: false);
        error.Severity = InfoBarSeverity.Error;
        error.Message = S.FavoriteOrderFailed;
        var content = Ui.Stack(8, error, list);
        content.Width = Math.Clamp(root.Size.Width - 96, 260, 484);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = Ui.ThemeOf(root),
            Title = S.ReorderFavorites,
            Content = content,
            PrimaryButtonText = S.Save,
            CloseButtonText = S.Cancel,
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            try
            {
                launcher.SaveFavoriteOrder(profileId, draft.Cast<Row>().Select(row => row.Id));
            }
            catch (Exception e)
            {
                args.Cancel = true;
                App.Log(e);
                error.IsOpen = true;
                dialog.PrimaryButtonText = S.Retry;
            }
        };
        void OnProfileChanged(object? sender, EventArgs e)
        {
            if (profileId != launcher.Profile.Id) dialog.Hide();
        }
        launcher.ProfileChanged += OnProfileChanged;
        try { await dialog.ShowAsync(); }
        finally { launcher.ProfileChanged -= OnProfileChanged; }
    }

    sealed class Row : ListViewItem
    {
        readonly TextBlock position = Ui.Secondary("");
        readonly Button top;
        readonly Button up;
        readonly Button down;
        public string Id { get; }

        public Row(string id, InstalledApp? app, FavoriteGizlet? stored, Action<Row, int?, Button> move)
        {
            Id = id;
            var name = app?.Manifest.NameIn(S.Language) ?? stored?.NameIn(S.Language);
            if (string.IsNullOrWhiteSpace(name)) name = id;
            Ui.AutomationName(this, name);
            var grip = Ui.Glyph("\uE76F");
            ToolTipService.SetToolTip(grip, S.DragToReorder);
            position.MinWidth = 20;
            var icon = app?.IconPath is { } path && File.Exists(path) ? new Uri(path) : null;
            var art = Ui.AppIcon(icon, app?.Manifest.Color ?? stored?.Color, name, 32);
            var details = Ui.Stack(2, Ui.Strong(name, wrap: false), Ui.Secondary(app is null ? S.NotInstalled : id, wrap: false));
            ToolTipService.SetToolTip(details, $"{name}\n{id}");

            Button ActionButton(string action, string key, int? delta, string? symbol = null)
            {
                var button = new Button { Content = symbol is { } glyph ? Ui.Glyph(glyph, 14) : action };
                Ui.AutomationName(button, $"{action} · {name}");
                AutomationProperties.SetAutomationId(button, $"Favorite{key}:{id}");
                ToolTipService.SetToolTip(button, action);
                button.Click += (_, _) => move(this, delta, button);
                return button;
            }
            top = ActionButton(S.MoveToTop, "Top", null);
            up = ActionButton(S.MoveUp, "Up", -1, "\uE74A");
            down = ActionButton(S.MoveDown, "Down", 1, "\uE74B");
            var actions = Ui.Row(4, top, up, down);
            var grid = new Grid { ColumnSpacing = 10, Padding = new Thickness(0, 6, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(Ui.Row(8, grip, position, art));
            Grid.SetColumn(details, 1);
            grid.Children.Add(details);
            Grid.SetColumn(actions, 2);
            grid.Children.Add(actions);
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            Content = grid;
        }

        public void SetPosition(int index, int count)
        {
            position.Text = (index + 1).ToString(CultureInfo.CurrentCulture);
            top.IsEnabled = up.IsEnabled = index > 0;
            down.IsEnabled = index < count - 1;
        }
    }
}
