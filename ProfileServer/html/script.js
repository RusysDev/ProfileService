document.addEventListener("DOMContentLoaded", () => {
    const views = {
        "/admin": { viewId: "view-admin", navId: "nav-admin", onShow: showAdmin },
        "/admin/limits": { viewId: "view-limits", navId: "nav-limits", onShow: showLimits },
        "/admin/message": { viewId: "view-message", navId: "nav-message", onShow: showMessage },
        "/admin/downloads": { viewId: "view-downloads", navId: "nav-downloads", onShow: showDownloads }
    };

    function normalizePath(pathname) {
        const clean = pathname.replace(/\/$/, "");
        return views[clean] ? clean : "/admin";
    }

    function navigate(pathname, push = false) {
        const route = normalizePath(pathname);
        if (push && window.location.pathname.replace(/\/$/, "") !== route) {
            history.pushState({}, "", route);
        }

        for (const [path, cfg] of Object.entries(views)) {
            const active = path === route;
            document.getElementById(cfg.viewId).style.display = active ? "block" : "none";
            document.getElementById(cfg.navId).style.textDecoration = active ? "underline" : "none";
        }

        views[route].onShow();
    }

    document.querySelectorAll("nav a").forEach(link => {
        link.addEventListener("click", (e) => {
            if (e.metaKey || e.ctrlKey || e.shiftKey || e.altKey || e.button !== 0) return;
            e.preventDefault();
            navigate(new URL(link.href).pathname, true);
        });
    });

    window.addEventListener("popstate", () => navigate(window.location.pathname, false));
    navigate(window.location.pathname, false);
});

function escapeHtml(value) {
    return String(value ?? "")
        .replace(/&/g, "&amp;")
        .replace(/</g, "&lt;")
        .replace(/>/g, "&gt;")
        .replace(/"/g, "&quot;")
        .replace(/'/g, "&#39;");
}

function normalizeTime(value) {
    if (!value) return null;
    return value.length === 5 ? `${value}:00` : value;
}

let adminBound = false;

function showAdmin() {
    const container = document.getElementById("sessions");

    if (!adminBound) {
        adminBound = true;

        container.addEventListener("input", (e) => {
            const card = e.target.closest(".card");
            if (card) updateSaveButtonVisibility(card);
        });

        container.addEventListener("click", (e) => {
            const btn = e.target.closest("button[data-action]");
            if (!btn) return;
            const card = btn.closest(".card");
            if (!card) return;
            const username = card.dataset.user;
            const action = btn.dataset.action;

            if (action === "adjust") {
                const limitInput = card.querySelector('[data-role="limit"]');
                const delta = parseInt(btn.dataset.delta, 10) || 0;
                limitInput.value = Math.max(0, (parseInt(limitInput.value, 10) || 0) + delta);
                updateSaveButtonVisibility(card);
            } else if (action === "save") {
                const limitVal = Math.max(0, parseInt(card.querySelector('[data-role="limit"]').value, 10) || 0);
                sendLimits(username, {
                    time: limitVal,
                    start: normalizeTime(card.querySelector('[data-role="start"]').value),
                    end: normalizeTime(card.querySelector('[data-role="end"]').value)
                }, btn);
            } else if (action === "lock") {
                sendLimits(username, {
                    time: 0,
                    start: normalizeTime(card.querySelector('[data-role="start"]').value),
                    end: normalizeTime(card.querySelector('[data-role="end"]').value)
                }, btn);
            }
        });

        window.addEventListener("focus", () => {
            if (document.getElementById("view-admin").style.display === "block" && !hasUnsavedSessionChanges()) {
                loadSessions();
            }
        });
    }

    loadSessions();
}

function updateSaveButtonVisibility(card) {
    const limit = card.querySelector('[data-role="limit"]');
    const start = card.querySelector('[data-role="start"]');
    const end = card.querySelector('[data-role="end"]');
    const saveBtn = card.querySelector('[data-role="save"]');
    if (!limit || !start || !end || !saveBtn) return;

    const dirty = limit.value !== limit.dataset.initial
        || start.value !== start.dataset.initial
        || end.value !== end.dataset.initial;
    saveBtn.style.display = dirty ? "" : "none";
}

function hasUnsavedSessionChanges() {
    return Array.from(document.querySelectorAll('#sessions button[data-role="save"]'))
        .some(btn => btn.style.display !== "none");
}

function loadSessions() {
    const container = document.getElementById("sessions");
    fetch("/admin/session")
        .then(response => {
            if (!response.ok) throw new Error(String(response.status));
            return response.json();
        })
        .then(data => {
            const cards = [];

            for (const [username, session] of Object.entries(data)) {
                const safeUser = escapeHtml(username);
                const isLocked = session.locked ? "🔒" : "🔓";
                const limitMin = Math.max(0, Math.round((session.limit || 0) / 60));
                const remainSec = Math.max(0, session.remain || 0);
                const remainMin = Math.round(remainSec / 60);
                const usedMin = Math.min(limitMin, Math.max(0, limitMin - remainMin));
                const percentage = limitMin > 0 ? Math.min(Math.max((usedMin / limitMin) * 100, 0), 100) : 0;
                const isExceeded = (session.remain ?? 0) <= 0 || session.locked;

                const remainDisplay = remainSec === 0 || remainSec >= 300
                    ? `${remainMin} min`
                    : `${Math.floor(remainSec / 60)} min ${remainSec % 60}s`;

                const startTime = escapeHtml(session.start ? session.start.substring(0, 5) : "");
                const endTime = escapeHtml(session.end ? session.end.substring(0, 5) : "");
                const scheduledMin = Number(session.time) || 0;

                cards.push(`<div class="card" data-user="${safeUser}">
                    <h3>${isLocked} ${safeUser}</h3>
                    <p><strong>Limitas:</strong> <input type="number" min="0" data-role="limit" value="${limitMin}" data-initial="${limitMin}" style="width: 70px;" /> min</p>
                    <p><strong>Liko:</strong> <span>${escapeHtml(remainDisplay)}</span></p>
                    <div class="btn-group">
                        <button type="button" class="incrBtn" data-action="adjust" data-delta="5">+5</button>
                        <button type="button" class="incrBtn" data-action="adjust" data-delta="10">+10</button>
                        <button type="button" class="incrBtn" data-action="adjust" data-delta="30">+30</button>
                        <button type="button" class="btn-green" data-action="save" data-role="save" style="display:none;">Išsaugoti</button>
                        <button type="button" class="btn-red" data-action="lock" style="${session.locked ? "display:none;" : ""}">Užrakinti</button>
                        <span style="flex:1;"></span>
                    </div>
                    <p style="margin-top: 15px;"><strong>Laikas:</strong><br>
                        <input type="time" data-role="start" value="${startTime}" data-initial="${startTime}" /> -
                        <input type="time" data-role="end" value="${endTime}" data-initial="${endTime}" />
                        (${scheduledMin} min)
                    </p>
                    <div class="progress-bar-container">
                        <div class="progress-bar ${isExceeded ? "exceeded" : ""}" style="width: ${percentage}%"></div>
                        <div class="progress-text">${usedMin} / ${limitMin} min</div>
                    </div>
                </div>`);
            }

            container.innerHTML = cards.join("");
        })
        .catch(() => {
            container.textContent = "Nepavyko užkrauti sesijos duomenų.";
        });
}

function sendLimits(username, payload, triggerBtn) {
    if (triggerBtn) triggerBtn.disabled = true;
    fetch(`/admin/limits/${encodeURIComponent(username)}`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(payload)
    })
        .then(res => {
            if (res.ok) {
                loadSessions();
            } else if (res.status === 404) {
                alert("Vartotojas nerastas.");
            } else {
                alert("Klaida išsaugant.");
            }
        })
        .catch(err => alert("Klaida: " + err))
        .finally(() => {
            if (triggerBtn) triggerBtn.disabled = false;
        });
}

let limitsBound = false;
let globalLimitsData = {};

function showLimits() {
    const validDays = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];
    const container = document.getElementById("schedules");
    const saveBtn = document.getElementById("saveBtn");

    if (!limitsBound) {
        limitsBound = true;
        saveBtn.addEventListener("click", () => {
            document.querySelectorAll("#schedules input[data-prop]").forEach(i => {
                globalLimitsData[i.dataset.user][i.dataset.prop] = i.value;
            });
            document.querySelectorAll("#schedules input[data-field]").forEach(i => {
                const field = i.dataset.field;
                if (field === "start" || field === "end") {
                    const normalized = normalizeTime(i.value);
                    if (normalized) {
                        globalLimitsData[i.dataset.user][i.dataset.day][field] = normalized;
                    }
                } else if (field === "time") {
                    globalLimitsData[i.dataset.user][i.dataset.day][field] = Math.max(0, parseInt(i.value, 10) || 0);
                }
            });

            saveBtn.disabled = true;
            fetch("/admin/config", {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify(globalLimitsData)
            })
                .then(res => alert(res.ok ? "Išsaugota!" : "Nepavyko išsaugoti konfigūracijos."))
                .catch(err => alert("Klaida: " + err))
                .finally(() => {
                    saveBtn.disabled = false;
                });
        });
    }

    fetch("/admin/config")
        .then(res => {
            if (!res.ok) throw new Error(String(res.status));
            return res.json();
        })
        .then(data => {
            globalLimitsData = data;
            const sections = [];

            for (const [username, configObj] of Object.entries(data)) {
                const safeUser = escapeHtml(username);
                const generalInputs = [];
                const tableRows = [];

                for (const [key, val] of Object.entries(configObj)) {
                    const safeKey = escapeHtml(key);
                    if (validDays.includes(key) && typeof val === "object" && val !== null) {
                        const start = escapeHtml(val.start ? val.start.substring(0, 5) : "");
                        const end = escapeHtml(val.end ? val.end.substring(0, 5) : "");
                        const dayLabel = escapeHtml(key.charAt(0).toUpperCase() + key.slice(1));
                        const timeVal = val.time ?? "";
                        tableRows.push(`<tr>
                            <td><strong>${dayLabel}</strong></td>
                            <td><input type="time" value="${start}" data-user="${safeUser}" data-day="${safeKey}" data-field="start"></td>
                            <td><input type="time" value="${end}" data-user="${safeUser}" data-day="${safeKey}" data-field="end"></td>
                            <td><input type="number" min="0" value="${escapeHtml(timeVal)}" data-user="${safeUser}" data-day="${safeKey}" data-field="time"></td>
                        </tr>`);
                    } else {
                        generalInputs.push(`<div style="margin-bottom: 8px; max-width: 400px;">
                            <label><strong>${safeKey}:</strong></label><br>
                            <input type="text" value="${escapeHtml(val ?? "")}" data-user="${safeUser}" data-prop="${safeKey}" style="width: 100%; padding: 4px;">
                        </div>`);
                    }
                }

                const tableHtml = tableRows.length
                    ? `<div class="table-responsive"><table border="1" cellpadding="5"><tr><th></th><th>Nuo</th><th>Iki</th><th>Laikas (min)</th></tr>${tableRows.join("")}</table></div>`
                    : "";
                sections.push(`<h3>${safeUser}</h3>${generalInputs.join("")}${tableHtml}<hr style="margin: 20px 0;">`);
            }

            container.innerHTML = sections.join("");
        })
        .catch(() => {
            container.textContent = "Nepavyko užkrauti konfigūracijos.";
        });
}

let messageBound = false;

function showMessage() {
    const userSelect = document.getElementById("userSelect");
    const userInputManual = document.getElementById("userInputManual");
    const form = document.getElementById("messageForm");
    const sendBtn = document.getElementById("sendBtn");

    if (!messageBound) {
        messageBound = true;

        userSelect.addEventListener("change", (e) => {
            if (e.target.value) userInputManual.value = e.target.value;
        });

        form.addEventListener("submit", (e) => {
            e.preventDefault();
            const username = userInputManual.value.trim();
            if (!username) return;

            const iconVal = document.getElementById("iconSelect").value;
            const payload = {
                title: document.getElementById("titleInput").value,
                message: document.getElementById("messageInput").value,
                icon: iconVal === "" ? null : parseInt(iconVal, 10),
                silent: document.getElementById("silentCheck").checked,
                priority: document.getElementById("priorityCheck").checked
            };

            sendBtn.disabled = true;
            fetch(`/admin/message/${encodeURIComponent(username)}`, {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify(payload)
            })
                .then(res => {
                    if (res.ok) {
                        document.getElementById("titleInput").value = "";
                        document.getElementById("messageInput").value = "";
                        alert("Pranešimas išsiųstas!");
                    } else if (res.status === 404) {
                        alert("Vartotojas nerastas.");
                    } else {
                        alert("Nepavyko išsiųsti pranešimo.");
                    }
                })
                .catch(err => alert("Klaida: " + err))
                .finally(() => {
                    sendBtn.disabled = false;
                });
        });
    }

    fetch("/admin/config")
        .then(res => {
            if (!res.ok) throw new Error(String(res.status));
            return res.json();
        })
        .then(data => {
            const current = userSelect.value;
            const options = ['<option value="">-- Pasirinkite vartotoją --</option>'];
            for (const username of Object.keys(data)) {
                const safe = escapeHtml(username);
                options.push(`<option value="${safe}">${safe}</option>`);
            }
            userSelect.innerHTML = options.join("");
            if (current && Object.prototype.hasOwnProperty.call(data, current)) {
                userSelect.value = current;
            }
        })
        .catch(() => { });
}

function formatBytes(bytes) {
    if (!Number.isFinite(bytes) || bytes < 0) return "0 B";
    if (bytes < 1024) return `${bytes} B`;
    if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
    return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
}

function showDownloads() {
    const container = document.getElementById("downloads-list");
    container.textContent = "Kraunama...";

    fetch("/admin/manifest")
        .then(res => {
            if (res.status === 404) return null;
            if (!res.ok) throw new Error(String(res.status));
            return res.json();
        })
        .then(manifest => {
            if (!manifest || !Array.isArray(manifest.files) || manifest.files.length === 0) {
                container.textContent = "Atsisiuntimo failai nerasti.";
                return;
            }

            const rows = manifest.files.map(f => {
                const safeName = escapeHtml(f.fileName);
                const safeCode = escapeHtml(f.buildCode || f.version || "-");
                const safeSha = escapeHtml(f.sha256 || "");
                const shortSha = safeSha ? `${safeSha.slice(0, 12)}…` : "-";
                const url = `/admin/download/${encodeURIComponent(f.fileName)}`;
                return `<tr>
                    <td><strong>${safeName}</strong></td>
                    <td><code>${safeCode}</code></td>
                    <td>${escapeHtml(formatBytes(f.size))}</td>
                    <td title="${safeSha}"><code>${shortSha}</code></td>
                    <td><a href="${url}" class="btn-green" style="display:inline-block;padding:6px 10px;text-decoration:none;">Atsisiųsti</a></td>
                </tr>`;
            }).join("");

            container.innerHTML = `<div class="card" style="max-width: 780px;">
                <h3>Versijos</h3>
                <p><strong>ProfileServer:</strong> <code>${escapeHtml(manifest.serverVersion || "-")}</code></p>
                <p><strong>Kliento paketas:</strong> <code>${escapeHtml(manifest.clientVersion || "-")}</code> (kodas: <code>${escapeHtml(manifest.clientBuildCode || "-")}</code>)</p>
                <p><strong>ProfileService:</strong> <code>${escapeHtml(manifest.serviceVersion || "-")}</code> | <strong>Toast:</strong> <code>${escapeHtml(manifest.toastVersion || "-")}</code></p>
                <div class="table-responsive">
                    <table border="1" cellpadding="5">
                        <tr><th>Failas</th><th>Build kodas</th><th>Dydis</th><th>SHA-256</th><th></th></tr>
                        ${rows}
                    </table>
                </div>
            </div>`;
        })
        .catch(() => {
            container.textContent = "Nepavyko užkrauti atsisiuntimų sąrašo.";
        });
}
