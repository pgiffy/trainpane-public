// Fills in the current version and size from the release workflow's latest.json.

fetch("/downloads/latest.json", { cache: "no-store" })
    .then((response) => (response.ok ? response.json() : Promise.reject(response.status)))
    .then((release) => {
        const megabytes = (size) => `${(size / 1e6).toFixed(1)} MB`;
        const date = new Date(release.date).toLocaleDateString(undefined, { day: "numeric", month: "long", year: "numeric" });
        document.getElementById("download").textContent = `↓ Download for Mac · ${release.version}`;
        document.getElementById("release-info").textContent =
            `Mac: version ${release.version} · ${date} · ${megabytes(release.size)} · Apple Silicon and Intel · macOS ${release.minimumMacOS} or later`;
        const windows = release.windows;
        if (windows) {
            document.getElementById("download-windows").textContent = `↓ Download for Windows · ${release.version}`;
            document.getElementById("release-windows").textContent =
                `Windows: version ${release.version} · ${date} · ${megabytes(windows.size)} · 64-bit · Windows ${windows.minimumWindows} or later`;
        } else {
            // Before the first release with a Windows build, the link would 404.
            document.getElementById("download-windows").hidden = true;
            document.getElementById("release-windows").textContent = "Windows: coming with the next release";
        }
    })
    .catch(() => {
        // The static text already says what's needed.
    });
