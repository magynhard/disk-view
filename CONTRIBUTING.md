# Contributing

## Development setup

Building from source requires Linux, the **.NET 10 SDK**, GTK **4.12+**,
libadwaita **1.5+**, `libudev`, `glib-compile-resources`, GNU `gettext`, and
desktop metadata validators (`appstreamcli`, `desktop-file-validate`).

On Arch Linux / Manjaro:

```sh
sudo pacman -S --needed dotnet-sdk gtk4 libadwaita systemd-libs gettext \
  appstream desktop-file-utils
```

On Debian / Ubuntu 24.04 or newer:

```sh
sudo apt install libgtk-4-1 libadwaita-1-0 libudev1 libglib2.0-dev-bin \
  gettext appstream desktop-file-utils
```

Install the .NET 10 SDK separately if your distribution does not package it.
Then run:

```sh
make setup
make run
```

`make setup` restores NuGet packages. `make build` builds the solution,
`make publish` creates a standalone self-contained single-file binary at
`bin/disk-view`, and `make install PREFIX="$HOME/.local"` installs it for your
user.

## Packaging

See [doc/packaging.md](doc/packaging.md) for building and testing AppImage and
Flatpak packages, publishing GitHub releases, and maintaining the signed Flatpak
repository.

## Checks

```sh
make test
make test-packaging
dotnet format DiskView.sln --verify-no-changes
make validate-metadata
python3 scripts/packaging.py verify
make build
make test-ui
git diff --check
```

The UI smoke test requires Xvfb, `xvfb-run`, and `dbus-run-session`.
Translation catalogs are in `po/`; run `make generate_locales` after changing
translatable messages.
