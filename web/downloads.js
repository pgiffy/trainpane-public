// Fills in the current versions and sizes on the home page's Download section from the
// release workflow's latest.json. The static text stands if it can't be read.

fetch("/downloads/latest.json", { cache: "no-store" })
    .then((response) => (response.ok ? response.json() : Promise.reject(response.status)))
    .then((release) => {
        const date = new Date(release.date).toLocaleDateString(undefined, { day: "numeric", month: "long", year: "numeric" });
        const megabytes = (size) => `${(size / 1e6).toFixed(1)} MB`;
        document.getElementById("download-mac").textContent = `↓ Download for Mac · ${release.version}`;
        document.getElementById("release-mac").textContent =
            `Version ${release.version} · ${date} · ${megabytes(release.size)} · Apple Silicon and Intel · macOS ${release.minimumMacOS} or later`;
        const windows = release.windows;
        if (windows) {
            document.getElementById("download-windows").textContent = `↓ Download for Windows · ${release.version}`;
            document.getElementById("release-windows").textContent =
                `Version ${release.version} · ${date} · ${megabytes(windows.size)} · 64-bit · Windows ${windows.minimumWindows} or later · updates itself`;
        } else {
            // Before the first release with a Windows build, the link would 404.
            document.getElementById("download-windows").hidden = true;
            document.getElementById("release-windows").textContent = "Coming with the next release.";
        }
    })
    .catch(() => {
        // The static text already says what's needed.
    });
