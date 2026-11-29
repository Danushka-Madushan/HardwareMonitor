(() => {
  const apiUrl = "https://api.github.com/repos/Danushka-Madushan/HardwareMonitor/releases/latest";

  function formatMegabytes(bytes) {
    if (typeof bytes !== "number" || !Number.isFinite(bytes) || bytes <= 0) {
      return null;
    }
    return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  }

  async function hydrateLatestRelease() {
    const controller = new AbortController();
    const timerId = window.setTimeout(() => controller.abort(), 6000);

    try {
      const response = await fetch(apiUrl, {
        headers: { Accept: "application/vnd.github+json" },
        signal: controller.signal
      });
      if (!response.ok) return;

      const release = await response.json();
      if (!release || !release.tag_name) return;

      const badge = document.getElementById("release-badge");
      if (badge) {
        badge.textContent = `Windows 10 & 11 · ${release.tag_name}`;
      }

      const releaseLink = document.getElementById("release-notes-link");
      if (releaseLink && typeof release.html_url === "string" && release.html_url.startsWith("https://")) {
        releaseLink.href = release.html_url;
        releaseLink.textContent = `Release Notes (${release.tag_name})`;
      }

      if (!Array.isArray(release.assets)) return;

      const assetMap = new Map();
      for (const asset of release.assets) {
        if (asset && typeof asset.name === "string") {
          assetMap.set(asset.name.toLowerCase(), asset);
        }
      }

      document.querySelectorAll("[data-asset]").forEach((anchor) => {
        const name = anchor.getAttribute("data-asset");
        if (!name) return;

        const match = assetMap.get(name.toLowerCase());
        if (!match) return;

        if (typeof match.browser_download_url === "string" && match.browser_download_url.startsWith("https://")) {
          anchor.setAttribute("href", match.browser_download_url);
        }
      });

      document.querySelectorAll("[data-size-for]").forEach((label) => {
        const name = label.getAttribute("data-size-for");
        if (!name) return;

        const match = assetMap.get(name.toLowerCase());
        const sizeLabel = match ? formatMegabytes(match.size) : null;
        if (sizeLabel) {
          label.textContent = label.classList.contains("btn-meta")
            ? `Standalone · ${sizeLabel}`
            : sizeLabel;
        }
      });
    } catch {
      // Offline or rate-limited: preserve static /releases/latest/download/ links silently.
    } finally {
      window.clearTimeout(timerId);
    }
  }

  function initModePreviewTabs() {
    const tablist = document.querySelector('[role="tablist"]');
    if (!tablist) return;

    const tabs = Array.from(tablist.querySelectorAll('[role="tab"]'));
    if (tabs.length === 0) return;

    const selectTab = (nextTab, moveFocus = false) => {
      for (const tab of tabs) {
        const isSelected = tab === nextTab;
        tab.setAttribute("aria-selected", isSelected ? "true" : "false");
        tab.tabIndex = isSelected ? 0 : -1;

        const panelId = tab.dataset.panel;
        const panel = panelId ? document.getElementById(panelId) : null;
        if (panel) {
          panel.hidden = !isSelected;
          if (isSelected) {
            panel.tabIndex = 0;
          } else {
            panel.removeAttribute("tabindex");
          }
        }
      }

      if (moveFocus) {
        nextTab.focus();
      }
    };

    for (const tab of tabs) {
      tab.addEventListener("click", () => selectTab(tab));
    }

    tablist.addEventListener("keydown", (event) => {
      const currentIndex = tabs.indexOf(document.activeElement);
      if (currentIndex < 0) return;

      let nextIndex = -1;
      if (event.key === "ArrowRight") {
        nextIndex = (currentIndex + 1) % tabs.length;
      } else if (event.key === "ArrowLeft") {
        nextIndex = (currentIndex - 1 + tabs.length) % tabs.length;
      } else if (event.key === "Home") {
        nextIndex = 0;
      } else if (event.key === "End") {
        nextIndex = tabs.length - 1;
      } else {
        return;
      }

      event.preventDefault();
      selectTab(tabs[nextIndex], true);
    });
  }

  initModePreviewTabs();
  hydrateLatestRelease();
})();
