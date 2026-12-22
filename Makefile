# Cross-platform Makefile for m4xmudovv.
# Works with POSIX make on Linux, macOS and Windows (Git Bash / WSL).
# Run `make` or `make help` to list the available targets.

SHELL := /bin/sh
DOTNET ?= dotnet
PYTHON ?= python3
PROJECT := src/m4xmudovv/m4xmudovv.csproj
LINUX_PROJECT := src/m4xmudovv.Linux/m4xmudovv.Linux.csproj
PUBLISH_DIR := publish
LINUX_PUBLISH_DIR := publish-linux

.DEFAULT_GOAL := help
.PHONY: help test build publish installer clean linux-build linux-run linux-publish linux-install

help: ## Show this help
	@echo "m4xmudovv build targets:"
	@echo ""
	@awk 'BEGIN {FS = ":.*## "} /^[a-zA-Z_-]+:.*## / {printf "  make %-14s %s\n", $$1, $$2}' $(MAKEFILE_LIST)
	@echo ""
	@echo "Typical flow: make test && make build"
	@echo "Linux (Avalonia) shell: make linux-run"
	@echo "Windows installer: make installer (Inno Setup required; see build-installer.sh)"

test: ## Run the Python regression tests
	$(PYTHON) tests/widgets_review_tests.py
	$(PYTHON) tests/linux_shell_tests.py
	$(PYTHON) tests/localization_tests.py
	$(PYTHON) tests/performance_tests.py
	$(PYTHON) tests/workshop_tests.py
	$(PYTHON) -m unittest discover -s backend/tests

build: ## Build the app in Release mode
	$(DOTNET) build $(PROJECT) -c Release

publish: ## Publish the self-contained Windows x64 app to publish/
	$(DOTNET) publish $(PROJECT) -c Release -r win-x64 --self-contained true \
		-p:PublishReadyToRun=true -p:DebugType=None -p:DebugSymbols=false \
		-o $(PUBLISH_DIR)

installer: ## Publish and build the Windows installer (build-installer.sh)
	./build-installer.sh

clean: ## Clean build outputs, publish/, publish-linux/ and dist/
	-$(DOTNET) clean $(PROJECT) -c Release
	-$(DOTNET) clean $(LINUX_PROJECT) -c Release
	rm -rf $(PUBLISH_DIR) $(LINUX_PUBLISH_DIR) dist

linux-build: ## Build the Linux (Avalonia) shell in Release mode
	$(DOTNET) build $(LINUX_PROJECT) -c Release

linux-run: ## Run the Linux (Avalonia) shell from source
	$(DOTNET) run --project $(LINUX_PROJECT)

linux-publish: ## Publish the self-contained Linux x64 shell to publish-linux/
	$(DOTNET) publish $(LINUX_PROJECT) -c Release -r linux-x64 --self-contained true \
		-o $(LINUX_PUBLISH_DIR)

linux-install: ## Publish and install the Linux shell for the current user
	./packaging/linux/install.sh
