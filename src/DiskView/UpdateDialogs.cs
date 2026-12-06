using DiskView.Core.Updater;
using static DiskView.Core.I18n.I18n;

namespace DiskView;

public static class UpdateDialogs
{
    public static void PresentUpdateDialog(
        Adw.ApplicationWindow parent,
        UpdateCheckResult result,
        Func<bool> isParentClosed,
        Func<UpdateReleaseInfo, string, CancellationToken, Action<UpdateProgress>, string> updateInstaller,
        Func<string, bool> appRelauncher,
        Action<CancellationTokenSource?> setInstallCts,
        Action onInstalled,
        Action<string> showToast)
    {
        var rel = result.Release;
        if (rel is null)
        {
            return;
        }

        var dialog = Adw.Dialog.New();
        dialog.SetTitle(Translate("Update Available"));
        dialog.SetContentWidth(500);
        dialog.SetContentHeight(440);

        var toolbar = Adw.ToolbarView.New();
        var header = Adw.HeaderBar.New();
        toolbar.AddTopBar(header);

        var body = Gtk.Box.New(Gtk.Orientation.Vertical, 14);
        body.SetMarginTop(12);
        body.SetMarginBottom(18);
        body.SetMarginStart(18);
        body.SetMarginEnd(18);

        var infoGroup = Adw.PreferencesGroup.New();
        var verRow = Adw.ActionRow.New();
        verRow.SetUseMarkup(false);
        verRow.SetTitle(Translate("New Version"));
        verRow.SetSubtitle($"{result.CurrentVersion} → {rel.Version}");
        infoGroup.Add(verRow);

        if (result.CanSelfUpdate && !string.IsNullOrEmpty(rel.AssetName))
        {
            var pkgRow = Adw.ActionRow.New();
            pkgRow.SetUseMarkup(false);
            pkgRow.SetTitle(Translate("Package"));
            pkgRow.SetSubtitle(rel.AssetSize > 0
                ? $"{rel.AssetName} ({Updater.FormatBytes(rel.AssetSize)})"
                : rel.AssetName);
            infoGroup.Add(pkgRow);
        }

        body.Append(infoGroup);

        if (!string.IsNullOrEmpty(rel.Notes))
        {
            var notesHeading = Gtk.Label.New(Translate("What's New"));
            notesHeading.SetHalign(Gtk.Align.Start);
            notesHeading.AddCssClass("heading");
            body.Append(notesHeading);

            var notesScroll = Gtk.ScrolledWindow.New();
            notesScroll.SetPolicy(Gtk.PolicyType.Never, Gtk.PolicyType.Automatic);
            notesScroll.SetVexpand(true);
            notesScroll.SetMinContentHeight(130);

            var notesView = Gtk.TextView.New();
            notesView.SetEditable(false);
            notesView.SetCursorVisible(false);
            notesView.SetWrapMode(Gtk.WrapMode.WordChar);
            notesView.AddCssClass("update-notes-view");
            notesView.GetBuffer()?.SetText(rel.Notes, -1);
            notesScroll.SetChild(notesView);
            body.Append(notesScroll);
        }

        var progressBox = Gtk.Box.New(Gtk.Orientation.Vertical, 6);
        progressBox.SetVisible(false);

        var statusLbl = Gtk.Label.New(string.Empty);
        statusLbl.SetName("update-status-label");
        statusLbl.SetHalign(Gtk.Align.Start);
        statusLbl.SetWrap(true);
        statusLbl.AddCssClass("dim-label");
        progressBox.Append(statusLbl);

        var progressBar = Gtk.ProgressBar.New();
        progressBar.SetName("update-progress-bar");
        progressBar.SetShowText(true);
        progressBox.Append(progressBar);
        body.Append(progressBox);

        var errCard = Gtk.Box.New(Gtk.Orientation.Vertical, 4);
        errCard.SetName("update-error-card");
        errCard.AddCssClass("update-error-card");
        errCard.SetVisible(false);

        var errLbl = Gtk.Label.New(string.Empty);
        errLbl.SetHalign(Gtk.Align.Start);
        errLbl.SetWrap(true);
        errLbl.SetSelectable(true);
        errCard.Append(errLbl);
        body.Append(errCard);

        var btnBox = Gtk.Box.New(Gtk.Orientation.Horizontal, 10);
        btnBox.SetHalign(Gtk.Align.End);
        btnBox.SetMarginTop(4);

        if (result.CanSelfUpdate && !string.IsNullOrEmpty(result.AppImagePath))
        {
            var resolvedAppImage = result.AppImagePath;
            var updating = false;
            string? updatedPath = null;
            CancellationTokenSource? installCts = null;

            var cancelBtn = Gtk.Button.NewWithLabel(Translate("Later"));
            cancelBtn.SetName("update-cancel-button");
            cancelBtn.AddCssClass("pill");

            var installBtn = Gtk.Button.NewWithLabel(Translate("Download & Install"));
            installBtn.SetName("update-install-button");
            installBtn.AddCssClass("suggested-action");
            installBtn.AddCssClass("pill");

            var restartBtn = Gtk.Button.NewWithLabel(Translate("Restart Now"));
            restartBtn.SetName("update-restart-button");
            restartBtn.AddCssClass("suggested-action");
            restartBtn.AddCssClass("pill");
            restartBtn.SetVisible(false);

            cancelBtn.OnClicked += (_, _) =>
            {
                if (updating)
                {
                    installCts?.Cancel();
                    statusLbl.SetText(Translate("Cancelling update…"));
                    cancelBtn.SetSensitive(false);
                }
                else
                {
                    dialog.Close();
                }
            };

            restartBtn.OnClicked += (_, _) =>
            {
                var pathToLaunch = updatedPath ?? resolvedAppImage;
                dialog.Close();
                appRelauncher(pathToLaunch);
                parent.Close();
            };

            installBtn.OnClicked += (_, _) =>
            {
                if (updating)
                {
                    return;
                }

                updating = true;
                dialog.SetCanClose(false);
                errCard.SetVisible(false);
                progressBox.SetVisible(true);
                progressBar.SetFraction(0.0);
                progressBar.SetText("0%");
                statusLbl.SetText(Translate("Downloading update…"));
                installBtn.SetSensitive(false);
                cancelBtn.SetLabel(Translate("Cancel"));

                installCts = new CancellationTokenSource();
                setInstallCts(installCts);
                var token = installCts.Token;

                _ = Task.Run(() =>
                {
                    string? donePath = null;
                    Exception? failure = null;
                    try
                    {
                        donePath = updateInstaller(rel, resolvedAppImage, token, prog =>
                        {
                            GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () =>
                            {
                                if (isParentClosed())
                                {
                                    return false;
                                }

                                var frac = Math.Clamp(prog.Fraction, 0.0, 1.0);
                                progressBar.SetFraction(frac);
                                progressBar.SetText($"{(int)Math.Round(frac * 100.0)}%");
                                statusLbl.SetText(prog.Stage switch
                                {
                                    "downloading" => Translate("Downloading update…"),
                                    "verifying" => Translate("Verifying SHA-256 checksum…"),
                                    "installing" => Translate("Installing update…"),
                                    _ => prog.Detail,
                                });
                                return false;
                            });
                        });
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }

                    GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () =>
                    {
                        if (isParentClosed())
                        {
                            return false;
                        }

                        updating = false;
                        dialog.SetCanClose(true);
                        setInstallCts(null);
                        cancelBtn.SetSensitive(true);
                        cancelBtn.SetLabel(Translate("Later"));

                        if (donePath is not null)
                        {
                            updatedPath = donePath;
                            onInstalled();
                            progressBar.SetFraction(1.0);
                            progressBar.SetText("100%");
                            statusLbl.SetText(Translate("Update installed. Restart Disk View to use version %{version}.", ("version", rel.Version)));
                            installBtn.SetVisible(false);
                            restartBtn.SetVisible(true);
                        }
                        else
                        {
                            progressBox.SetVisible(false);
                            installBtn.SetSensitive(true);
                            if (!token.IsCancellationRequested)
                            {
                                errLbl.SetText(failure?.Message ?? Translate("Update failed."));
                                errCard.SetVisible(true);
                            }
                        }

                        return false;
                    });
                });
            };

            btnBox.Append(cancelBtn);
            btnBox.Append(installBtn);
            btnBox.Append(restartBtn);
        }
        else
        {
            var hintLbl = Gtk.Label.New(Translate("In-app updates are only available for the AppImage package."));
            hintLbl.SetHalign(Gtk.Align.Start);
            hintLbl.SetWrap(true);
            hintLbl.AddCssClass("dim-label");
            body.Append(hintLbl);

            var closeBtn = Gtk.Button.NewWithLabel(Translate("Close"));
            closeBtn.AddCssClass("pill");
            closeBtn.OnClicked += (_, _) => dialog.Close();

            var openBtn = Gtk.Button.NewWithLabel(Translate("Open Release Page"));
            openBtn.SetName("update-open-release-button");
            openBtn.AddCssClass("suggested-action");
            openBtn.AddCssClass("pill");
            openBtn.OnClicked += (_, _) =>
            {
                OpenReleaseUri(parent, rel.ReleaseUrl, showToast);
                dialog.Close();
            };

            btnBox.Append(closeBtn);
            btnBox.Append(openBtn);
        }

        body.Append(btnBox);
        toolbar.SetContent(body);
        dialog.SetChild(toolbar);
        dialog.Present(parent);
    }

    private static void OpenReleaseUri(Adw.ApplicationWindow parent, string url, Action<string> showToast)
    {
        var launcher = Gtk.UriLauncher.New(url);
        _ = launcher.LaunchAsync(parent).ContinueWith(task =>
        {
            if (task.IsFaulted || (task.IsCompletedSuccessfully && !task.Result))
            {
                GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () =>
                {
                    showToast(Translate("Could not open release page."));
                    return false;
                });
            }
        });
    }
}
