(() => {
  "use strict";
  const stages = document.querySelectorAll(".replica-stage");
  const scaleStage = (stage) => {
    if (stage.clientWidth) {
      stage.style.setProperty(
        "--replica-scale",
        stage.clientWidth / Number(stage.dataset.baseWidth),
      );
    }
  };
  const resizeObserver = new ResizeObserver((entries) => {
    entries.forEach(({ target }) => scaleStage(target));
  });
  stages.forEach((stage) => {
    scaleStage(stage);
    resizeObserver.observe(stage);
  });

  const header = document.querySelector(".site-header");
  if (header) {
    const heroActions = document.querySelector(".hero-actions");
    const syncHeader = () => {
      header.classList.toggle("is-scrolled", window.scrollY > 8);
      if (heroActions) {
        header.classList.toggle(
          "is-past-hero",
          heroActions.getBoundingClientRect().bottom < 64,
        );
      }
    };
    syncHeader();
    window.addEventListener("scroll", syncHeader, { passive: true });
    window.addEventListener("resize", syncHeader, { passive: true });
  }

  const popovers = [
    ...document.querySelectorAll(".language-picker"),
    ...document.querySelectorAll(".mobile-menu"),
    ...document.querySelectorAll(".windows-download-picker"),
  ].filter(Boolean);

  document.addEventListener("click", (event) => {
    popovers.forEach((picker) => {
      if (!picker.contains(event.target)) picker.open = false;
    });
  });

  document.addEventListener("keydown", (event) => {
    if (event.key !== "Escape") return;
    popovers.forEach((picker) => {
      if (!picker.open) return;
      picker.open = false;
      picker.querySelector("summary")?.focus();
    });
  });

  // Dynamically refresh Windows single-file download links to always track the latest GitHub Release.
  const winLinks = document.querySelectorAll("a[data-win-arch]");
  if (winLinks.length > 0 && typeof fetch === "function") {
    fetch("https://api.github.com/repos/3egirlsdream/Mac-Explorer/releases/latest", {
      headers: { Accept: "application/vnd.github+json" },
    })
      .then((res) => (res.ok ? res.json() : null))
      .then((release) => {
        if (!release || !Array.isArray(release.assets)) return;
        const x64 = release.assets.find((a) => /^MExplorer-.*-win-x64\.exe$/i.test(a.name));
        const arm64 = release.assets.find((a) => /^MExplorer-.*-win-arm64\.exe$/i.test(a.name));
        winLinks.forEach((link) => {
          const arch = link.dataset.winArch;
          if (arch === "x64" && x64?.browser_download_url) link.href = x64.browser_download_url;
          if (arch === "arm64" && arm64?.browser_download_url) link.href = arm64.browser_download_url;
        });
      })
      .catch(() => {});
  }

  const mobileMenu = document.querySelector(".mobile-menu");
  if (mobileMenu) {
    mobileMenu.querySelectorAll("a").forEach((link) => {
      link.addEventListener("click", () => {
        mobileMenu.open = false;
      });
    });
  }

  const showcase = document.querySelector(".showcase");
  if (showcase) {
    const windows = [...showcase.querySelectorAll(".showcase-window")];
    const allThemes = windows.map((win) => win.dataset.themeId).filter(Boolean);

    const setTheme = (selectedTheme) => {
      if (!allThemes.includes(selectedTheme)) return;
      const ordered = [
        ...allThemes.filter((id) => id !== selectedTheme),
        selectedTheme,
      ];
      windows.forEach((win, idx) => {
        const nextTheme = ordered[idx];
        allThemes.forEach((id) => win.classList.remove(`theme-${id}`));
        win.classList.add(`theme-${nextTheme}`);
        win.dataset.themeId = nextTheme;
      });
    };

    windows.forEach((win) => {
      if (!win.classList.contains("showcase-back")) return;
      win.addEventListener("click", () => {
        if (win.dataset.themeId) setTheme(win.dataset.themeId);
      });
    });
  }
})();
