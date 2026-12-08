using DiskView.Core.Cli;
using static DiskView.Core.I18n.I18n;

namespace DiskView;

public static class CliCommandDialog
{
    public static void Present(
        Adw.ApplicationWindow parent,
        CliCommandManager manager,
        Func<bool> isParentClosed,
        Action<string> showToast)
    {
        var dialog = Adw.Dialog.New();
        dialog.SetTitle(Translate("CLI Command"));
        dialog.SetContentWidth(500);

        var toolbar = Adw.ToolbarView.New();
        toolbar.AddTopBar(Adw.HeaderBar.New());

        var body = Gtk.Box.New(Gtk.Orientation.Vertical, 16);
        body.SetMarginTop(16);
        body.SetMarginBottom(20);
        body.SetMarginStart(20);
        body.SetMarginEnd(20);

        var introLbl = Gtk.Label.New(Translate("Make the disk-view command available in your terminal so you can run CLI commands directly without typing flatpak run or the AppImage path."));
        introLbl.SetHalign(Gtk.Align.Start);
        introLbl.SetWrap(true);
        introLbl.SetXalign(0.0f);
        introLbl.AddCssClass("dim-label");
        body.Append(introLbl);

        var group = Adw.PreferencesGroup.New();

        var statusRow = Adw.ActionRow.New();
        statusRow.SetName("cli-command-status-row");
        statusRow.SetUseMarkup(false);
        statusRow.SetTitle(Translate("Status"));
        group.Add(statusRow);

        var userRow = Adw.ActionRow.New();
        userRow.SetUseMarkup(false);
        userRow.SetTitle(Translate("Current User"));
        group.Add(userRow);

        var systemRow = Adw.ActionRow.New();
        systemRow.SetUseMarkup(false);
        systemRow.SetTitle(Translate("System-Wide"));
        group.Add(systemRow);

        body.Append(group);

        var pathHint = Gtk.Label.New(string.Empty);
        pathHint.SetHalign(Gtk.Align.Start);
        pathHint.SetWrap(true);
        pathHint.SetXalign(0.0f);
        pathHint.AddCssClass("caption");
        pathHint.AddCssClass("dim-label");
        pathHint.SetVisible(false);
        body.Append(pathHint);

        var actionBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        actionBox.SetHalign(Gtk.Align.End);
        actionBox.SetMarginTop(4);

        var removeBtn = Gtk.Button.NewWithLabel(Translate("Remove"));
        removeBtn.SetName("cli-command-remove-button");
        removeBtn.AddCssClass("destructive-action");
        removeBtn.AddCssClass("pill");

        var systemBtn = Gtk.Button.NewWithLabel(Translate("Install System-Wide"));
        systemBtn.SetName("cli-command-install-system-button");
        systemBtn.AddCssClass("pill");

        var userBtn = Gtk.Button.NewWithLabel(Translate("Install for User"));
        userBtn.SetName("cli-command-install-user-button");
        userBtn.AddCssClass("suggested-action");
        userBtn.AddCssClass("pill");

        actionBox.Append(removeBtn);
        actionBox.Append(systemBtn);
        actionBox.Append(userBtn);
        body.Append(actionBox);

        var busy = false;

        void RefreshDialogState()
        {
            var st = manager.InspectStatus();
            if (st.SystemInstalled)
            {
                statusRow.SetSubtitle(st.SystemUpToDate
                    ? Translate("Installed system-wide (%{path})", ("path", st.SystemPath))
                    : Translate("Installed system-wide, needs update (%{path})", ("path", st.SystemPath)));
            }
            else if (st.UserInstalled)
            {
                statusRow.SetSubtitle(st.UserUpToDate
                    ? Translate("Installed for current user (%{path})", ("path", st.UserPath))
                    : Translate("Installed for current user, needs update (%{path})", ("path", st.UserPath)));
            }
            else if (st.UserConflict || st.SystemConflict)
            {
                statusRow.SetSubtitle(Translate("Managed by another installation"));
            }
            else
            {
                statusRow.SetSubtitle(Translate("Not installed"));
            }

            userRow.SetSubtitle(st.UserConflict
                ? Translate("Existing unmanaged file at %{path}", ("path", st.UserPath))
                : st.UserInstalled
                    ? (st.UserUpToDate ? st.UserPath : Translate("Outdated at %{path}", ("path", st.UserPath)))
                    : Translate("Not installed (%{path})", ("path", st.UserPath)));

            systemRow.SetSubtitle(st.SystemConflict
                ? Translate("Existing unmanaged file at %{path}", ("path", st.SystemPath))
                : st.SystemInstalled
                    ? (st.SystemUpToDate ? st.SystemPath : Translate("Outdated at %{path}", ("path", st.SystemPath)))
                    : Translate("Not installed (%{path})", ("path", st.SystemPath)));

            if (!st.UserBinInPath && !st.SystemInstalled)
            {
                pathHint.SetText(Translate("Note: %{dir} is not currently in your PATH. Install system-wide or add it to your shell profile.", ("dir", Path.GetDirectoryName(st.UserPath) ?? "~/.local/bin")));
                pathHint.SetVisible(true);
            }
            else
            {
                pathHint.SetVisible(false);
            }

            userBtn.SetLabel(st.UserInstalled && !st.UserUpToDate ? Translate("Update for User") : Translate("Install for User"));
            systemBtn.SetLabel(st.SystemInstalled && !st.SystemUpToDate ? Translate("Update System-Wide") : Translate("Install System-Wide"));

            userBtn.SetSensitive(!busy && !st.UserConflict && !(st.UserInstalled && st.UserUpToDate));
            systemBtn.SetSensitive(!busy && !st.SystemConflict && !(st.SystemInstalled && st.SystemUpToDate));
            removeBtn.SetSensitive(!busy && st.AnyInstalled);
        }

        void SetBusy(bool value)
        {
            busy = value;
            dialog.SetCanClose(!value);
            RefreshDialogState();
        }

        void RunAsync(string fallbackError, Action work, string successMessage)
        {
            if (busy)
            {
                return;
            }

            SetBusy(true);
            var cancelledMsg = Translate("Authorization was cancelled.");
            _ = Task.Run(() =>
            {
                string? err = null;
                try
                {
                    work();
                }
                catch (CliCommandException ex)
                {
                    err = ex.Cancelled ? cancelledMsg : (string.IsNullOrEmpty(ex.Message) ? fallbackError : ex.Message);
                }
                catch (Exception ex)
                {
                    err = string.IsNullOrEmpty(ex.Message) ? fallbackError : ex.Message;
                }

                GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () =>
                {
                    if (isParentClosed())
                    {
                        return false;
                    }

                    SetBusy(false);
                    showToast(err ?? successMessage);
                    return false;
                });
            });
        }

        userBtn.OnClicked += (_, _) => RunAsync(
            Translate("Could not install CLI command."),
            () => manager.InstallUser(),
            Translate("CLI command installed at %{path}.", ("path", manager.UserCommandPath)));

        systemBtn.OnClicked += (_, _) => RunAsync(
            Translate("Could not install CLI command."),
            () => manager.InstallSystem(),
            Translate("CLI command installed at %{path}.", ("path", manager.SystemCommandPath)));

        removeBtn.OnClicked += (_, _) => RunAsync(
            Translate("Could not remove CLI command."),
            () => manager.RemoveAll(),
            Translate("CLI command removed."));

        RefreshDialogState();

        toolbar.SetContent(body);
        dialog.SetChild(toolbar);
        dialog.Present(parent);
    }
}
