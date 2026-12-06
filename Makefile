.PHONY: setup build publish run test test-ui format clean install install-bundle uninstall locales generate_locales validate-metadata appimage flatpak test-packaging

PREFIX ?= /usr/local
DESTDIR ?=
CONFIGURATION ?= Debug
RID ?= linux-$(shell uname -m | sed 's/x86_64/x64/; s/aarch64/arm64/')
SELF_CONTAINED ?= true
PUBLISH_TRIMMED ?= true
NUGET_SOURCE ?=
APP_ID = de.magynhard.DiskView
LANGUAGES = $(strip $(file <po/LINGUAS))
MO_FILES = $(foreach lang,$(LANGUAGES),po/$(lang)/LC_MESSAGES/$(APP_ID).mo)

ifeq ($(SELF_CONTAINED),true)
ifeq ($(PUBLISH_TRIMMED),true)
TRIM_FLAGS = -p:PublishTrimmed=true -p:TrimMode=partial \
	-p:DebuggerSupport=false -p:EnableUnsafeBinaryFormatterSerialization=false \
	-p:EventSourceSupport=false -p:HttpActivityPropagationSupport=false \
	-p:MetadataUpdaterSupport=false -p:MetricsSupport=false
endif
endif

PUBLISH_EXTRA_FLAGS = $(if $(NUGET_SOURCE),--source "$(NUGET_SOURCE)")

setup:
	dotnet restore DiskView.sln $(PUBLISH_EXTRA_FLAGS)

data/disk-view.gresource: data/disk-view.gresource.xml data/icons/de.magynhard.DiskView.svg
	glib-compile-resources --sourcedir=data --target=$@ $<

build: locales data/disk-view.gresource
	dotnet build DiskView.sln -c $(CONFIGURATION)

publish: locales data/disk-view.gresource
	mkdir -p bin
	dotnet publish src/DiskView/DiskView.csproj -c Release -r $(RID) --self-contained $(SELF_CONTAINED) \
		$(PUBLISH_EXTRA_FLAGS) \
		-p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true \
		-p:DebugType=none -p:DebugSymbols=false $(TRIM_FLAGS) -o build/publish
	install -Dm755 build/publish/disk-view bin/disk-view

run: build
	dotnet run --no-build -c $(CONFIGURATION) --project src/DiskView/DiskView.csproj

test: locales
	dotnet test tests/DiskView.Tests/DiskView.Tests.csproj -c $(CONFIGURATION)

test-ui: locales data/disk-view.gresource
	mkdir -p build
	dotnet build tests/DiskView.SmokeTests/DiskView.SmokeTests.csproj -c $(CONFIGURATION)
	dbus-run-session -- xvfb-run -a -s "-screen 0 1920x1200x24" env GDK_BACKEND=x11 GDK_SCALE=1 GDK_DPI_SCALE=1 GSK_RENDERER=cairo GTK_A11Y=none LANGUAGE=en dotnet run --no-build -c $(CONFIGURATION) --project tests/DiskView.SmokeTests/DiskView.SmokeTests.csproj

format:
	dotnet format DiskView.sln

clean:
	dotnet clean DiskView.sln
	rm -rf bin/disk-view build/publish build/bundle
	rm -f data/disk-view.gresource $(MO_FILES)

locales: $(MO_FILES)

po/%/LC_MESSAGES/$(APP_ID).mo: po/%/LC_MESSAGES/$(APP_ID).po
	msgfmt --check --check-format $< -o $@

generate_locales:
	xgettext --from-code=UTF-8 --language=C# --keyword=Translate --keyword=TranslateCount:1,2 --package-name="Disk View" --msgid-bugs-address="https://github.com/magynhard/disk-view/issues" --copyright-holder="Matthäus J. N. Beyrle" --files-from=po/POTFILES -o po/$(APP_ID).pot
	@for lang in $(LANGUAGES); do \
		msgmerge --update --backup=none --no-fuzzy-matching "po/$$lang/LC_MESSAGES/$(APP_ID).po" "po/$(APP_ID).pot" || exit $$?; \
	done

install-data: locales
	install -Dm644 data/$(APP_ID).desktop "$(DESTDIR)$(PREFIX)/share/applications/$(APP_ID).desktop"
	install -Dm644 data/$(APP_ID).metainfo.xml "$(DESTDIR)$(PREFIX)/share/metainfo/$(APP_ID).metainfo.xml"
	install -Dm644 data/icons/$(APP_ID).svg "$(DESTDIR)$(PREFIX)/share/icons/hicolor/scalable/apps/$(APP_ID).svg"
	install -Dm644 LICENSE "$(DESTDIR)$(PREFIX)/share/licenses/$(APP_ID)/LICENSE"
	@for lang in $(LANGUAGES); do \
		install -Dm644 "po/$$lang/LC_MESSAGES/$(APP_ID).mo" "$(DESTDIR)$(PREFIX)/share/locale/$$lang/LC_MESSAGES/$(APP_ID).mo" || exit $$?; \
	done

install: publish install-data
	install -Dm755 bin/disk-view "$(DESTDIR)$(PREFIX)/bin/disk-view"

install-bundle: locales data/disk-view.gresource install-data
	rm -rf build/bundle
	dotnet publish src/DiskView/DiskView.csproj -c Release -r $(RID) --self-contained $(SELF_CONTAINED) \
		$(PUBLISH_EXTRA_FLAGS) \
		-p:PublishSingleFile=false -p:DebugType=none -p:DebugSymbols=false $(TRIM_FLAGS) -o build/bundle
	rm -f build/bundle/libcoreclrtraceptprovider.so
	rm -rf "$(DESTDIR)$(PREFIX)/lib/disk-view"
	mkdir -p "$(DESTDIR)$(PREFIX)/lib/disk-view" "$(DESTDIR)$(PREFIX)/bin"
	cp -a build/bundle/. "$(DESTDIR)$(PREFIX)/lib/disk-view/"
	chmod 755 "$(DESTDIR)$(PREFIX)/lib/disk-view/disk-view"
	ln -sfn ../lib/disk-view/disk-view "$(DESTDIR)$(PREFIX)/bin/disk-view"

uninstall:
	rm -rf "$(DESTDIR)$(PREFIX)/lib/disk-view"
	rm -f "$(DESTDIR)$(PREFIX)/share/metainfo/$(APP_ID).metainfo.xml"
	rm -f "$(DESTDIR)$(PREFIX)/share/licenses/$(APP_ID)/LICENSE"
	rm -f "$(DESTDIR)$(PREFIX)/bin/disk-view" "$(DESTDIR)$(PREFIX)/share/applications/$(APP_ID).desktop" "$(DESTDIR)$(PREFIX)/share/icons/hicolor/scalable/apps/$(APP_ID).svg" "$(DESTDIR)$(PREFIX)/share/licenses/disk-view/LICENSE"
	@for lang in $(LANGUAGES); do \
		rm -f "$(DESTDIR)$(PREFIX)/share/locale/$$lang/LC_MESSAGES/$(APP_ID).mo" || exit $$?; \
	done

validate-metadata:
	desktop-file-validate data/$(APP_ID).desktop
	appstreamcli validate --no-net --pedantic data/$(APP_ID).metainfo.xml

appimage:
	bash scripts/build-appimage.sh

flatpak:
	bash scripts/build-flatpak.sh

test-packaging:
	python3 -m unittest discover -s tests -v
