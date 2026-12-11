TARGET := target/debug
LIB := $(TARGET)/libtrainpane
# Swift bindings generated from the built library on every build, so the Swift side can
# never drift from the Rust interface. Build output, not checked in.
BINDINGS := target/uniffi
APP := TrainPane
# The oldest macOS the app runs on, matching LSMinimumSystemVersion in Info.plist. Without
# it, swiftc and the Rust objects default to the macOS of the Mac doing the build, and the
# app refuses to open on anything older.
MIN_MACOS := 13.0
export MACOSX_DEPLOYMENT_TARGET := $(MIN_MACOS)
ARCH := $(shell uname -m)
BUNDLE_ID := com.trainpane.Trainpane
# Ad hoc ("-") unless given a certificate. The release workflow passes the Developer ID
# Application identity, which also needs the hardened runtime and a secure timestamp for
# Apple to notarize the app.
SIGN_IDENTITY ?= -
SIGN_FLAGS := $(if $(filter -,$(SIGN_IDENTITY)),,--options runtime --timestamp)
# The released app adds everything under apps/macos/Pro and compiles the shared files with
# PRO defined (see "Editions" in the README); `make build EDITION=free` builds without it.
EDITION ?= $(if $(wildcard apps/macos/Pro),pro,free)
SRC := apps/macos/App.swift apps/macos/SensorStore.swift apps/macos/Stores.swift apps/macos/Theme.swift \
	apps/macos/PanelContent.swift apps/macos/MovablePanel.swift apps/macos/Chrome.swift \
	apps/macos/ContentView.swift apps/macos/WorkoutPush.swift apps/macos/SessionLog.swift apps/macos/Onboarding.swift \
	apps/macos/PlanLibrary.swift apps/macos/WorkoutCreator.swift apps/macos/FtpResult.swift
ifeq ($(EDITION),pro)
SRC += $(wildcard apps/macos/Pro/*.swift)
EDITION_FLAGS := -D PRO
endif

.PHONY: build bindings release run test clean

SWIFT_FLAGS := -parse-as-library -import-objc-header $(BINDINGS)/trainpaneFFI.h $(EDITION_FLAGS) \
	-framework SwiftUI -framework CoreBluetooth -framework WebKit -framework AuthenticationServices
SWIFT_INPUTS := $(SRC) $(BINDINGS)/trainpane.swift

# Everything in the bundle besides the executable, then the signature over all of it.
define bundle
	cp apps/macos/Info.plist $(APP).app/Contents/Info.plist
	cp apps/macos/Assets/AppIcon.icns $(APP).app/Contents/Resources/AppIcon.icns
	# Strava's own Connect with Strava button, unmodified (brand guidelines).
	cp apps/macos/Assets/ConnectWithStrava.png apps/macos/Assets/ConnectWithStrava@2x.png $(APP).app/Contents/Resources/
	# Landscape panel (paid edition): the vendored generator, unmodified, plus the script
	# that drives it.
	$(if $(filter pro,$(EDITION)),mkdir -p $(APP).app/Contents/Resources/landscape && \
		cp vendor/shan-shui-inf/index.html vendor/shan-shui-inf/LICENSE apps/macos/Pro/landscape-bridge.js \
		$(APP).app/Contents/Resources/landscape/)
	# Seal Info.plist into a bundle signature under a fixed identifier. Without this,
	# `swiftc` only leaves an ad hoc, linker-applied signature on the bare Mach-O
	# binary (Info.plist copied in afterward, never sealed), so macOS has no stable
	# code identity to hang a TCC grant on and the Bluetooth "Allow" prompt resets on
	# every rebuild. Signing the whole bundle to one identifier here means approving
	# Bluetooth once (System Settings > Privacy & Security > Bluetooth, or the system
	# prompt on first launch) sticks across rebuilds.
	codesign --force --deep --sign "$(SIGN_IDENTITY)" $(SIGN_FLAGS) --identifier $(BUNDLE_ID) $(APP).app
endef

bindings:
	cargo build -p trainpane
	cargo run -q -p uniffi-bindgen -- generate --library $(LIB).dylib --language swift --out-dir $(BINDINGS)

# A debug build for this Mac's architecture.
build: bindings
	mkdir -p $(APP).app/Contents/MacOS $(APP).app/Contents/Resources
	# The static archive is named outright: `-ltrainpane` would pick the dylib that
	# sits next to it and leave the app depending on a file outside its bundle.
	swiftc -target $(ARCH)-apple-macos$(MIN_MACOS) $(SWIFT_FLAGS) $(SWIFT_INPUTS) $(LIB).a \
		-o $(APP).app/Contents/MacOS/$(APP)
	$(bundle)

# An optimised universal build (Apple Silicon and Intel), as shipped to testers. Run by
# .github/workflows/release.yml. Needs rustup's targets
# (`rustup target add aarch64-apple-darwin x86_64-apple-darwin`); Homebrew's Rust has
# neither, and its standard library is built for its own macOS, not MIN_MACOS.
UNIVERSAL := target/universal
release:
	cargo build -p trainpane --release --target aarch64-apple-darwin
	cargo build -p trainpane --release --target x86_64-apple-darwin
	cargo run -q -p uniffi-bindgen -- generate --library target/aarch64-apple-darwin/release/libtrainpane.dylib \
		--language swift --out-dir $(BINDINGS)
	rm -rf $(APP).app
	mkdir -p $(UNIVERSAL) $(APP).app/Contents/MacOS $(APP).app/Contents/Resources
	lipo -create target/aarch64-apple-darwin/release/libtrainpane.a target/x86_64-apple-darwin/release/libtrainpane.a \
		-output $(UNIVERSAL)/libtrainpane.a
	swiftc -O -target arm64-apple-macos$(MIN_MACOS) $(SWIFT_FLAGS) $(SWIFT_INPUTS) $(UNIVERSAL)/libtrainpane.a \
		-o $(UNIVERSAL)/$(APP)-arm64
	swiftc -O -target x86_64-apple-macos$(MIN_MACOS) $(SWIFT_FLAGS) $(SWIFT_INPUTS) $(UNIVERSAL)/libtrainpane.a \
		-o $(UNIVERSAL)/$(APP)-x86_64
	lipo -create $(UNIVERSAL)/$(APP)-arm64 $(UNIVERSAL)/$(APP)-x86_64 -output $(APP).app/Contents/MacOS/$(APP)
	$(bundle)

run: build
	open $(APP).app

# Decoders, plans and ERG decisions, distance, recording and logging are all pure Rust, so
# they test without the app, a window or a trainer.
test:
	cargo test -p trainpane

clean:
	rm -rf $(APP).app target
