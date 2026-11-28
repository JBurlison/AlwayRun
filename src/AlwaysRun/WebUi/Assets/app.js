(() => {
    "use strict";

    let currentState = {
        machineName: "",
        autoRestartPaused: false,
        apps: []
    };
    let searchFilter = "";
    let pendingRemoveId = null;
    let activeHistoryAppId = null;
    let browseMode = "file";
    let browseCurrentPath = "";
    let browseParentPath = null;
    let eventSource = null;

    const $ = (id) => document.getElementById(id);

    const els = {
        hostName: $("host-name"),
        connPill: $("connection-pill"),
        mcpSep: $("mcp-sep"),
        mcpBadge: $("mcp-badge"),
        globalPauseToggle: $("global-pause-toggle"),
        globalPauseBanner: $("global-pause-banner"),
        statTotal: $("stat-total"),
        statRunning: $("stat-running"),
        statPaused: $("stat-paused"),
        statStopped: $("stat-stopped"),
        searchInput: $("search-input"),
        emptyState: $("empty-state"),
        appsTable: $("apps-table"),
        appsTbody: $("apps-tbody"),
        appModal: $("app-modal"),
        appModalTitle: $("app-modal-title"),
        appForm: $("app-form"),
        appFormError: $("app-form-error"),
        fieldId: $("field-id"),
        fieldName: $("field-name"),
        fieldPath: $("field-path"),
        fieldArgs: $("field-args"),
        fieldWorkdir: $("field-workdir"),
        fieldDelay: $("field-delay"),
        fieldSchedEnabled: $("field-sched-enabled"),
        fieldSchedHours: $("field-sched-hours"),
        fieldSchedMethod: $("field-sched-method"),
        fieldGracefulCmd: $("field-graceful-cmd"),
        psBypassRow: $("ps-bypass-row"),
        fieldPsBypass: $("field-ps-bypass"),
        browseModal: $("browse-modal"),
        browseModalTitle: $("browse-modal-title"),
        browsePathInput: $("browse-path-input"),
        browseList: $("browse-list"),
        browseError: $("browse-error"),
        btnBrowseUp: $("btn-browse-up"),
        btnBrowseSelectDir: $("btn-browse-select-dir"),
        historyModal: $("history-modal"),
        historyModalTitle: $("history-modal-title"),
        historySummary: $("history-summary"),
        historyTbody: $("history-tbody"),
        confirmModal: $("confirm-modal"),
        confirmMessage: $("confirm-modal-message"),
        toastContainer: $("toast-container")
    };

    function showToast(message, type = "info") {
        const toast = document.createElement("div");
        toast.className = `toast ${type === "error" ? "toast-error" : type === "success" ? "toast-success" : ""}`;
        toast.textContent = message;
        els.toastContainer.appendChild(toast);
        setTimeout(() => toast.remove(), 4000);
    }

    async function api(method, url, body = null) {
        const opts = {
            method,
            headers: {}
        };
        if (body !== null) {
            opts.headers["Content-Type"] = "application/json";
            opts.body = JSON.stringify(body);
        }

        const res = await fetch(url, opts);
        let data = null;
        try {
            data = await res.json();
        } catch {
            // Non-JSON error body
        }

        if (!res.ok) {
            throw new Error(data?.error || `Request failed (${res.status})`);
        }
        return data;
    }

    function formatTime(iso) {
        if (!iso) return "Never";
        const d = new Date(iso);
        return Number.isNaN(d.getTime()) ? "Never" : d.toLocaleString();
    }

    function formatUptime(timeSpan) {
        if (!timeSpan || typeof timeSpan !== "string") return "-";
        // System.Text.Json serializes TimeSpan as "[-][d.]hh:mm:ss[.fffffff]"
        const match = timeSpan.match(/^(?:(\d+)\.)?(\d{2}):(\d{2}):(\d{2})(?:\.(\d+))?$/);
        if (!match) return timeSpan;
        const days = parseInt(match[1] || "0", 10);
        const hours = parseInt(match[2], 10);
        const mins = parseInt(match[3], 10);
        const secs = parseInt(match[4], 10);
        if (days > 0) return `${days}d ${hours}h ${mins}m`;
        if (hours > 0) return `${hours}h ${mins}m ${secs}s`;
        if (mins > 0) return `${mins}m ${secs}s`;
        return `${secs}s`;
    }

    function formatStatusLabel(status) {
        switch ((status || "").toLowerCase()) {
            case "running": return "Running";
            case "stopped": return "Stopped";
            case "paused": return "Paused";
            case "starting": return "Starting...";
            case "error": return "Error";
            default: return status || "Unknown";
        }
    }

    function formatEventType(type) {
        switch (type) {
            case "started": return "Started";
            case "crashed": return "Crashed";
            case "restarted": return "Restarted";
            case "restartFailed": return "Restart Failed";
            case "stopped": return "Stopped";
            case "paused": return "Paused";
            case "resumed": return "Resumed";
            case "scheduledRestart": return "Scheduled Restart";
            default: return type || "";
        }
    }

    function formatMethod(method) {
        switch (method) {
            case "forceKill": return "ForceKill";
            case "gracefulCommand": return "Graceful";
            case "ctrlCThenY": return "Ctrl+C/Y";
            default: return method || "";
        }
    }

    function renderState() {
        const apps = currentState.apps || [];
        els.hostName.textContent = currentState.machineName || "AlwaysRun Host";
        const mcpOn = !!currentState.mcpEnabled;
        els.mcpSep.classList.toggle("hidden", !mcpOn);
        els.mcpBadge.classList.toggle("hidden", !mcpOn);
        els.globalPauseToggle.checked = !!currentState.autoRestartPaused;
        els.globalPauseBanner.classList.toggle("hidden", !currentState.autoRestartPaused);

        const running = apps.filter((a) => a.status === "running").length;
        const paused = apps.filter((a) => a.status === "paused" || a.isPaused).length;
        const stoppedOrError = apps.filter((a) => a.status === "stopped" || a.status === "error").length;

        els.statTotal.textContent = String(apps.length);
        els.statRunning.textContent = String(running);
        els.statPaused.textContent = String(paused);
        els.statStopped.textContent = String(stoppedOrError);

        const q = searchFilter.trim().toLowerCase();
        const filtered = q
            ? apps.filter((a) =>
                (a.displayName || "").toLowerCase().includes(q) ||
                (a.filePath || "").toLowerCase().includes(q))
            : apps;

        const isEmpty = apps.length === 0;
        els.emptyState.classList.toggle("hidden", !isEmpty);
        els.appsTable.classList.toggle("hidden", isEmpty);

        els.appsTbody.innerHTML = "";
        for (const app of filtered) {
            const tr = document.createElement("tr");

            // Status
            const tdStatus = document.createElement("td");
            const badge = document.createElement("span");
            badge.className = `status-badge status-${(app.status || "stopped").toLowerCase()}`;
            badge.textContent = formatStatusLabel(app.status);
            tdStatus.appendChild(badge);
            if (app.status === "error" && app.errorMessage) {
                const err = document.createElement("div");
                err.className = "status-error-msg";
                err.textContent = app.errorMessage;
                tdStatus.appendChild(err);
            }
            tr.appendChild(tdStatus);

            // Application
            const tdApp = document.createElement("td");
            const nameRow = document.createElement("div");
            nameRow.className = "app-name";
            const nameText = document.createElement("span");
            nameText.textContent = app.displayName;
            const tag = document.createElement("span");
            tag.className = "type-tag";
            tag.textContent = app.appType;
            nameRow.append(nameText, tag);
            const pathDiv = document.createElement("div");
            pathDiv.className = "app-path";
            pathDiv.textContent = app.arguments ? `${app.filePath} ${app.arguments}` : app.filePath;
            tdApp.append(nameRow, pathDiv);
            tr.appendChild(tdApp);

            // Schedule
            const tdSched = document.createElement("td");
            const schedSpan = document.createElement("span");
            schedSpan.className = `sched-pill ${app.scheduledRestartEnabled ? "active" : ""}`;
            schedSpan.textContent = app.scheduledRestartEnabled
                ? `Every ${app.scheduledRestartIntervalHours}h · ${formatMethod(app.scheduledRestartMethod)}`
                : "Off";
            tdSched.appendChild(schedSpan);
            tr.appendChild(tdSched);

            // Last Start
            const tdStart = document.createElement("td");
            tdStart.textContent = formatTime(app.lastStartTime);
            tr.appendChild(tdStart);

            // Last Exit
            const tdExit = document.createElement("td");
            tdExit.textContent = formatTime(app.lastExitTime);
            tr.appendChild(tdExit);

            // Exit Code
            const tdCode = document.createElement("td");
            tdCode.textContent = app.lastExitCode === null || app.lastExitCode === undefined ? "-" : String(app.lastExitCode);
            tr.appendChild(tdCode);

            // Actions
            const tdActions = document.createElement("td");
            tdActions.className = "col-actions";
            const actionsWrap = document.createElement("div");
            actionsWrap.className = "row-actions";

            const canStart = app.status === "stopped" || app.status === "error";
            const canStop = app.status === "running" || app.status === "starting";

            if (canStart) {
                actionsWrap.appendChild(makeBtn("Start", "btn btn-primary btn-sm", () => runAppAction(app, "start", "Started")));
            } else if (canStop) {
                actionsWrap.appendChild(makeBtn("Stop", "btn btn-secondary btn-sm", () => runAppAction(app, "stop", "Stopped")));
            }

            if (app.isPaused) {
                actionsWrap.appendChild(makeBtn("Resume", "btn btn-primary btn-sm", () => runAppAction(app, "resume", "Resumed")));
            } else {
                actionsWrap.appendChild(makeBtn("Pause", "btn btn-secondary btn-sm", () => runAppAction(app, "pause", "Paused")));
            }

            actionsWrap.appendChild(makeBtn("Edit", "btn btn-secondary btn-sm", () => openEditModal(app)));
            actionsWrap.appendChild(makeBtn("History", "btn btn-secondary btn-sm", () => openHistoryModal(app)));
            actionsWrap.appendChild(makeBtn("Remove", "btn btn-danger btn-sm", () => openRemoveConfirm(app)));

            tdActions.appendChild(actionsWrap);
            tr.appendChild(tdActions);
            els.appsTbody.appendChild(tr);
        }
    }

    function makeBtn(label, className, onClick) {
        const btn = document.createElement("button");
        btn.type = "button";
        btn.className = className;
        btn.textContent = label;
        btn.addEventListener("click", onClick);
        return btn;
    }

    async function runAppAction(app, action, verb) {
        try {
            const state = await api("POST", `/api/apps/${app.id}/${action}`);
            if (state && state.apps) {
                currentState = state;
                renderState();
            }
            showToast(`${verb}: ${app.displayName}`, "success");
        } catch (err) {
            showToast(err.message, "error");
        }
    }

    function syncFormDynamicFields() {
        const schedOn = els.fieldSchedEnabled.checked;
        els.fieldSchedHours.disabled = !schedOn;
        els.fieldSchedMethod.disabled = !schedOn;
        els.fieldGracefulCmd.disabled = !schedOn || els.fieldSchedMethod.value !== "gracefulCommand";

        const isPs1 = els.fieldPath.value.trim().toLowerCase().endsWith(".ps1");
        els.psBypassRow.classList.toggle("hidden", !isPs1);
    }

    function openAddModal() {
        els.appModalTitle.textContent = "Add Application";
        els.fieldId.value = "";
        els.fieldName.value = "";
        els.fieldPath.value = "";
        els.fieldArgs.value = "";
        els.fieldWorkdir.value = "";
        els.fieldDelay.value = "2";
        els.fieldSchedEnabled.checked = false;
        els.fieldSchedHours.value = "24";
        els.fieldSchedMethod.value = "forceKill";
        els.fieldGracefulCmd.value = "";
        els.fieldPsBypass.checked = false;
        els.appFormError.classList.add("hidden");
        syncFormDynamicFields();
        els.appModal.classList.remove("hidden");
        els.fieldName.focus();
    }

    function openEditModal(app) {
        els.appModalTitle.textContent = "Edit Application";
        els.fieldId.value = app.id;
        els.fieldName.value = app.displayName || "";
        els.fieldPath.value = app.filePath || "";
        els.fieldArgs.value = app.arguments || "";
        els.fieldWorkdir.value = app.workingDirectory || "";
        els.fieldDelay.value = String(app.restartDelaySeconds ?? 2);
        els.fieldSchedEnabled.checked = !!app.scheduledRestartEnabled;
        els.fieldSchedHours.value = String(app.scheduledRestartIntervalHours ?? 24);
        els.fieldSchedMethod.value = app.scheduledRestartMethod || "forceKill";
        els.fieldGracefulCmd.value = app.gracefulShutdownCommand || "";
        els.fieldPsBypass.checked = !!app.usePowerShellBypass;
        els.appFormError.classList.add("hidden");
        syncFormDynamicFields();
        els.appModal.classList.remove("hidden");
        els.fieldName.focus();
    }

    async function handleSaveApp(e) {
        e.preventDefault();
        els.appFormError.classList.add("hidden");

        const payload = {
            displayName: els.fieldName.value.trim(),
            filePath: els.fieldPath.value.trim(),
            arguments: els.fieldArgs.value.trim() || null,
            workingDirectory: els.fieldWorkdir.value.trim(),
            restartDelaySeconds: parseInt(els.fieldDelay.value, 10),
            scheduledRestartEnabled: els.fieldSchedEnabled.checked,
            scheduledRestartIntervalHours: parseInt(els.fieldSchedHours.value, 10) || 24,
            scheduledRestartMethod: els.fieldSchedMethod.value,
            gracefulShutdownCommand: els.fieldGracefulCmd.value.trim() || null,
            usePowerShellBypass: els.fieldPsBypass.checked
        };

        const id = els.fieldId.value;
        try {
            if (id) {
                await api("PUT", `/api/apps/${id}`, payload);
                showToast(`Updated: ${payload.displayName}`, "success");
            } else {
                await api("POST", "/api/apps", payload);
                showToast(`Added: ${payload.displayName}`, "success");
            }
            els.appModal.classList.add("hidden");
            await refreshState();
        } catch (err) {
            els.appFormError.textContent = err.message;
            els.appFormError.classList.remove("hidden");
        }
    }

    async function openBrowseModal(mode) {
        browseMode = mode;
        els.browseModalTitle.textContent = mode === "dir" ? "Select Working Directory" : "Select Application or Script";
        els.btnBrowseSelectDir.classList.toggle("hidden", mode !== "dir");
        els.browseModal.classList.remove("hidden");

        let startPath = "";
        if (mode === "dir" && els.fieldWorkdir.value.trim()) {
            startPath = els.fieldWorkdir.value.trim();
        } else if (els.fieldPath.value.trim()) {
            const p = els.fieldPath.value.trim();
            const sep = Math.max(p.lastIndexOf("\\"), p.lastIndexOf("/"));
            if (sep > 0) startPath = p.slice(0, sep);
        }

        await loadBrowseDirectory(startPath);
    }

    async function loadBrowseDirectory(path) {
        els.browseError.classList.add("hidden");
        els.browseList.innerHTML = "<div class='browse-item'>Loading...</div>";
        try {
            const url = `/api/fs?mode=${encodeURIComponent(browseMode)}&path=${encodeURIComponent(path || "")}`;
            const data = await api("GET", url);
            browseCurrentPath = data.currentPath || "";
            browseParentPath = data.parentPath;
            els.browsePathInput.value = browseCurrentPath || "Drives";
            els.btnBrowseUp.disabled = browseParentPath === null || browseParentPath === undefined;
            els.btnBrowseSelectDir.disabled = !browseCurrentPath;

            els.browseList.innerHTML = "";
            if (!data.entries || data.entries.length === 0) {
                els.browseList.innerHTML = "<div class='browse-item'>No matching items in this folder.</div>";
                return;
            }

            for (const entry of data.entries) {
                const row = document.createElement("div");
                row.className = "browse-item";
                const kind = document.createElement("span");
                kind.className = `browse-kind ${entry.isDirectory ? "" : "file"}`;
                kind.textContent = entry.isDirectory ? "DIR" : "FILE";
                const label = document.createElement("span");
                label.textContent = entry.name;
                row.append(kind, label);
                row.addEventListener("click", () => {
                    if (entry.isDirectory) {
                        loadBrowseDirectory(entry.path);
                    } else {
                        els.fieldPath.value = entry.path;
                        if (!els.fieldName.value.trim()) {
                            const dot = entry.name.lastIndexOf(".");
                            els.fieldName.value = dot > 0 ? entry.name.slice(0, dot) : entry.name;
                        }
                        if (!els.fieldWorkdir.value.trim() && browseCurrentPath) {
                            els.fieldWorkdir.value = browseCurrentPath;
                        }
                        syncFormDynamicFields();
                        els.browseModal.classList.add("hidden");
                    }
                });
                els.browseList.appendChild(row);
            }
        } catch (err) {
            if (path) {
                // Fall back to drive list if saved path does not exist
                await loadBrowseDirectory("");
                return;
            }
            els.browseList.innerHTML = "";
            els.browseError.textContent = err.message;
            els.browseError.classList.remove("hidden");
        }
    }

    async function openHistoryModal(app) {
        activeHistoryAppId = app.id;
        els.historyModalTitle.textContent = `Recovery History — ${app.displayName}`;
        els.historySummary.textContent = "Loading...";
        els.historyTbody.innerHTML = "";
        els.historyModal.classList.remove("hidden");

        try {
            const data = await api("GET", `/api/apps/${app.id}/history`);
            const events = data.events || [];
            const crashes = events.filter((e) => e.eventType === "crashed").length;
            const recoveries = events.filter((e) => e.eventType === "restarted").length;
            els.historySummary.textContent = `${events.length} event(s) — ${crashes} crash(es), ${recoveries} recovery(ies)`;

            if (events.length === 0) {
                els.historyTbody.innerHTML = "<tr><td colspan='6'>No recovery events recorded.</td></tr>";
                return;
            }

            for (const ev of events) {
                const tr = document.createElement("tr");
                const cells = [
                    formatTime(ev.timestamp),
                    formatEventType(ev.eventType),
                    ev.exitCode === null || ev.exitCode === undefined ? "-" : String(ev.exitCode),
                    formatUptime(ev.uptime),
                    ev.attemptNumber > 0 ? `#${ev.attemptNumber}` : "-",
                    ev.error || ""
                ];
                cells.forEach((val, idx) => {
                    const td = document.createElement("td");
                    td.textContent = val;
                    if (idx === 1) td.className = `ev-${ev.eventType}`;
                    tr.appendChild(td);
                });
                els.historyTbody.appendChild(tr);
            }
        } catch (err) {
            els.historySummary.textContent = `Failed to load history: ${err.message}`;
        }
    }

    function openRemoveConfirm(app) {
        pendingRemoveId = app.id;
        els.confirmMessage.textContent = `Are you sure you want to remove '${app.displayName}'? This will stop the process and clear its recovery history.`;
        els.confirmModal.classList.remove("hidden");
    }

    async function refreshState() {
        const state = await api("GET", "/api/state");
        currentState = state;
        renderState();
    }

    function connectEvents() {
        if (eventSource) {
            eventSource.close();
        }

        els.connPill.textContent = "Connecting";
        els.connPill.className = "conn-pill conn-connecting";

        eventSource = new EventSource("/api/events");
        eventSource.addEventListener("open", () => {
            els.connPill.textContent = "Live";
            els.connPill.className = "conn-pill conn-live";
        });
        eventSource.addEventListener("state", (ev) => {
            try {
                currentState = JSON.parse(ev.data);
                renderState();
                els.connPill.textContent = "Live";
                els.connPill.className = "conn-pill conn-live";
            } catch {
                // Ignore malformed event
            }
        });
        eventSource.addEventListener("error", () => {
            els.connPill.textContent = "Reconnecting";
            els.connPill.className = "conn-pill conn-connecting";
        });
    }

    // Wire events
    els.mcpBadge.addEventListener("click", async () => {
        const endpoint = `${window.location.origin}/mcp`;
        try {
            if (navigator.clipboard && navigator.clipboard.writeText) {
                await navigator.clipboard.writeText(endpoint);
                showToast(`Copied MCP URL: ${endpoint}`, "success");
            } else {
                showToast(`MCP URL: ${endpoint}`, "info");
            }
        } catch {
            showToast(`MCP URL: ${endpoint}`, "info");
        }
    });
    $("btn-add").addEventListener("click", openAddModal);
    $("btn-empty-add").addEventListener("click", openAddModal);
    els.appForm.addEventListener("submit", handleSaveApp);
    els.fieldPath.addEventListener("input", syncFormDynamicFields);
    els.fieldSchedEnabled.addEventListener("change", syncFormDynamicFields);
    els.fieldSchedMethod.addEventListener("change", syncFormDynamicFields);
    $("btn-browse-file").addEventListener("click", () => openBrowseModal("file"));
    $("btn-browse-dir").addEventListener("click", () => openBrowseModal("dir"));
    els.btnBrowseUp.addEventListener("click", () => loadBrowseDirectory(browseParentPath || ""));
    els.btnBrowseSelectDir.addEventListener("click", () => {
        if (browseCurrentPath) {
            els.fieldWorkdir.value = browseCurrentPath;
            els.browseModal.classList.add("hidden");
        }
    });

    els.globalPauseToggle.addEventListener("change", async () => {
        const paused = els.globalPauseToggle.checked;
        try {
            currentState = await api("POST", "/api/settings/auto-restart-paused", { paused });
            renderState();
            showToast(paused ? "Automatic restarts paused" : "Automatic restarts resumed", "success");
        } catch (err) {
            els.globalPauseToggle.checked = !paused;
            showToast(err.message, "error");
        }
    });

    $("btn-start-all").addEventListener("click", async () => {
        try {
            currentState = await api("POST", "/api/apps/start-all");
            renderState();
            showToast("Started all non-paused applications", "success");
        } catch (err) { showToast(err.message, "error"); }
    });

    $("btn-stop-all").addEventListener("click", async () => {
        try {
            currentState = await api("POST", "/api/apps/stop-all");
            renderState();
            showToast("Stopped all applications", "success");
        } catch (err) { showToast(err.message, "error"); }
    });

    $("btn-pause-all").addEventListener("click", async () => {
        try {
            currentState = await api("POST", "/api/apps/pause-all");
            renderState();
            showToast("Paused all applications", "success");
        } catch (err) { showToast(err.message, "error"); }
    });

    $("btn-resume-all").addEventListener("click", async () => {
        try {
            currentState = await api("POST", "/api/apps/resume-all");
            renderState();
            showToast("Resumed all applications", "success");
        } catch (err) { showToast(err.message, "error"); }
    });

    $("btn-clear-history").addEventListener("click", async () => {
        if (!activeHistoryAppId) return;
        try {
            await api("DELETE", `/api/apps/${activeHistoryAppId}/history`);
            els.historySummary.textContent = "History cleared";
            els.historyTbody.innerHTML = "<tr><td colspan='6'>No recovery events recorded.</td></tr>";
            showToast("History cleared", "success");
        } catch (err) { showToast(err.message, "error"); }
    });

    $("btn-confirm-remove").addEventListener("click", async () => {
        if (!pendingRemoveId) return;
        const id = pendingRemoveId;
        pendingRemoveId = null;
        els.confirmModal.classList.add("hidden");
        try {
            currentState = await api("DELETE", `/api/apps/${id}`);
            renderState();
            showToast("Application removed", "success");
        } catch (err) { showToast(err.message, "error"); }
    });

    els.searchInput.addEventListener("input", () => {
        searchFilter = els.searchInput.value;
        renderState();
    });

    document.querySelectorAll("[data-close]").forEach((btn) => {
        btn.addEventListener("click", () => {
            $(btn.getAttribute("data-close")).classList.add("hidden");
        });
    });

    document.addEventListener("keydown", (e) => {
        if (e.key === "Escape") {
            for (const modal of [els.browseModal, els.confirmModal, els.historyModal, els.appModal]) {
                if (!modal.classList.contains("hidden")) {
                    modal.classList.add("hidden");
                    break;
                }
            }
        }
    });

    // Initial load + SSE live updates
    refreshState().catch((err) => showToast(err.message, "error"));
    connectEvents();
})();
