const LEVELS = { Trace: 0, Debug: 1, Information: 2, Warning: 3, Error: 4, Critical: 5 };
const LEVEL_LABELS = { Trace: "TRACE", Debug: "DEBUG", Information: "INFO", Warning: "WARN", Error: "ERROR", Critical: "CRIT" };
const MAX_LOGS = 2000;
const CHANNEL_ID_REGEX = /^UC[A-Za-z0-9_-]{22}$/;
// @handle or a youtube.com address, the backend checks the details and looks up the channel id
const CHANNEL_HANDLE_REGEX = /^@\S{3,30}$/;
const CHANNEL_URL_REGEX = /(^|[/.])youtube\.com\//i;
// a newly added channel is scraped within this time, its name and icon are polled for until then
const NEW_CHANNEL_POLL_MS = 60000;

const state = {
    lastLogId: 0,
    logs: [],
    statusTimer: null,
    logTimer: null,
    channels: [],
    editingChannelId: null,
    wasRefreshing: false,
    pollChannelsUntil: 0
};

const nameCollator = new Intl.Collator("lt", { sensitivity: "base" });

const $ = id => document.getElementById(id);

const dashboardVisible = () => !$("dashboardView").classList.contains("d-none");

// ---------- helpers ----------

function escapeHtml(value) {
    return String(value ?? "")
        .replaceAll("&", "&amp;")
        .replaceAll("<", "&lt;")
        .replaceAll(">", "&gt;")
        .replaceAll('"', "&quot;")
        .replaceAll("'", "&#39;");
}

function parseTags(value) {
    return value
        .split(",")
        .map(tag => tag.trim())
        .filter(tag => tag !== "");
}

function showMessage(element, ok, text) {
    element.className = `small mt-2 ${ok ? "text-success" : "text-danger"}`;
    element.textContent = text;
}

function isSecureContextForLogin() {
    return location.protocol === "https:"
        || ["localhost", "127.0.0.1", "[::1]"].includes(location.hostname);
}

async function api(path, options = {}) {
    const response = await fetch(path, {
        credentials: "same-origin",
        cache: "no-store",
        ...options
    });

    let body = null;

    try {
        body = await response.json();
    } catch {
    }

    if (response.status === 401 && path !== "/api/admin/login") {
        showLogin();
        throw new Error("Unauthorized");
    }

    return { response, body };
}

// ---------- views ----------

function showLogin() {
    stopPolling();

    $("dashboardView").classList.add("d-none");
    $("logout").classList.add("d-none");
    $("loginView").classList.remove("d-none");

    const secure = isSecureContextForLogin();

    $("insecureWarning").classList.toggle("d-none", secure);
    $("password").disabled = !secure;
    $("loginButton").disabled = !secure;

    if (secure)
        $("password").focus();
}

function showDashboard() {
    $("loginView").classList.add("d-none");
    $("dashboardView").classList.remove("d-none");
    $("logout").classList.remove("d-none");

    startPolling();
    loadChannels();
}

// ---------- login ----------

$("loginForm").addEventListener("submit", async event => {
    event.preventDefault();

    const input = $("password");
    const error = $("loginError");

    error.classList.add("d-none");

    // the password goes straight into the request body and the field is cleared right away
    const body = JSON.stringify({ password: input.value });
    input.value = "";

    $("loginButton").disabled = true;

    try {
        const { response, body: result } = await api("/api/admin/login", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body
        });

        if (response.ok) {
            showDashboard();
            return;
        }

        let message = result?.error ?? `Prisijungti nepavyko (${response.status})`;

        if (response.status === 429) {
            const retryAfter = response.headers.get("Retry-After");

            if (retryAfter)
                message += ` (${retryAfter} s)`;
        }

        error.textContent = message;
        error.classList.remove("d-none");
        input.focus();
    } catch {
        error.textContent = "Nepavyko pasiekti serverio";
        error.classList.remove("d-none");
    } finally {
        $("loginButton").disabled = false;
    }
});

$("logout").addEventListener("click", async () => {
    try {
        await api("/api/admin/logout", { method: "POST" });
    } catch {
    }

    state.lastLogId = 0;
    state.logs = [];
    $("logView").innerHTML = "";

    state.channels = [];
    state.editingChannelId = null;
    $("channelTable").innerHTML = "";

    showLogin();
});

// ---------- status & refresh ----------

async function loadStatus() {

    let data;

    try {
        ({ body: data } = await api("/api/admin/status"));
    } catch {
        // network hiccup, keep trying unless we got logged out
        if (dashboardVisible())
            state.statusTimer = setTimeout(loadStatus, 10000);

        return;
    }

    if (!data) {
        state.statusTimer = setTimeout(loadStatus, 10000);
        return;
    }

    $("statChannels").textContent = data.totalChannels;

    const lastRefresh = new Date(data.lastRefresh);

    $("statLastRefresh").textContent =
        lastRefresh.getUTCFullYear() < 2000 ? "Niekada" : lastRefresh.toLocaleString("lt-LT");

    const { scraped, total } = data.progress;

    $("statState").textContent =
        data.isRefreshing ? `Renkama ${scraped} / ${total}` : "Laukia";

    $("refreshButton").disabled = data.isRefreshing;

    // names and icons come in while scraping, and once more when it's done
    if (data.isRefreshing || state.wasRefreshing || Date.now() < state.pollChannelsUntil)
        loadChannels();

    state.wasRefreshing = data.isRefreshing;

    $("refreshProgress").classList.toggle("d-none", !data.isRefreshing);
    $("refreshProgress").querySelector(".progress-bar").style.width =
        `${total > 0 ? Math.round(scraped / total * 100) : 0}%`;

    // poll faster while something is happening
    state.statusTimer = setTimeout(loadStatus, data.isRefreshing ? 3000 : 10000);
}

$("refreshButton").addEventListener("click", async () => {

    const message = $("refreshMessage");

    $("refreshButton").disabled = true;

    try {
        const { response, body } = await api("/api/admin/refresh", { method: "POST" });

        message.className = `small mt-2 ${response.ok ? "text-success" : "text-danger"}`;
        message.textContent = response.ok ? "Atnaujinimas pradėtas" : (body?.error ?? `Nepavyko (${response.status})`);
    } catch {
        return;
    }

    clearTimeout(state.statusTimer);
    loadStatus();
});

// ---------- channels ----------

async function loadChannels() {

    let response, body;

    try {
        ({ response, body } = await api("/api/admin/channels"));
    } catch {
        return;
    }

    if (!response.ok || !Array.isArray(body)) {
        showMessage($("channelMessage"), false, body?.error ?? `Nepavyko gauti kanalų (${response.status})`);
        return;
    }

    state.channels = body;

    // re-rendering would throw away the tags being edited, it's rendered after save or cancel
    if (state.editingChannelId === null)
        renderChannels();
}

function channelVisible(channel) {
    const search = $("channelSearch").value.trim().toLowerCase();

    return search === ""
        || channel.channelId.toLowerCase().includes(search)
        || (channel.name ?? "").toLowerCase().includes(search)
        || channel.tags.some(tag => tag.toLowerCase().includes(search));
}

function renderChannels() {

    // not scraped yet first, so newly added channels are easy to spot
    const visible = state.channels
        .filter(channelVisible)
        .sort((a, b) =>
            (a.name === null) !== (b.name === null)
                ? (a.name === null ? -1 : 1)
                : nameCollator.compare(a.name ?? a.channelId, b.name ?? b.channelId));

    $("channelTable").innerHTML = visible
        .map(channel => {
            const id = escapeHtml(channel.channelId);
            const url = `https://www.youtube.com/channel/${encodeURIComponent(channel.channelId)}`;
            const editing = channel.channelId === state.editingChannelId;

            const icon = channel.iconUrl
                ? `<img src="${escapeHtml(channel.iconUrl)}" alt="" loading="lazy" referrerpolicy="no-referrer" class="channel-admin-icon">`
                : `<span class="channel-admin-icon"></span>`;

            const name = channel.name !== null
                ? `<div class="fw-semibold">${escapeHtml(channel.name)}</div>`
                : `<div class="fst-italic text-body-secondary">Dar nenuskaitytas</div>`;

            const tags = editing
                ? `<input type="text" class="form-control form-control-sm" data-role="tags"
                          value="${escapeHtml(channel.tags.join(", "))}" aria-label="Žymos">`
                : channel.tags.map(tag => `<span class="channel-tag">${escapeHtml(tag)}</span>`).join(" ");

            const actions = editing
                ? `<button type="button" class="btn btn-accent btn-sm" data-action="save">Išsaugoti</button>
                   <button type="button" class="btn btn-outline-secondary btn-sm" data-action="cancel">Atšaukti</button>`
                : `<button type="button" class="btn btn-outline-secondary btn-sm" data-action="edit">Redaguoti</button>
                   <button type="button" class="btn btn-outline-danger btn-sm" data-action="delete">Ištrinti</button>`;

            return `
                <tr data-id="${id}">
                    <td>${icon}</td>
                    <td>
                        ${name}
                        <a href="${url}" target="_blank" rel="noopener" class="channel-admin-id">${id}</a>
                    </td>
                    <td>${tags}</td>
                    <td class="text-end text-nowrap">${actions}</td>
                </tr>
            `;
        })
        .join("");

    $("channelCount").textContent =
        `Kanalai: ${visible.length} iš ${state.channels.length}`;

    if (state.editingChannelId !== null) {
        const input = $("channelTable").querySelector('[data-role="tags"]');

        input?.focus();
        input?.setSelectionRange(input.value.length, input.value.length);
    }
}

function editChannel(channelId) {
    state.editingChannelId = channelId;
    renderChannels();
}

async function saveChannelTags(row) {

    const channelId = row.dataset.id;
    const tags = parseTags(row.querySelector('[data-role="tags"]').value);

    row.querySelectorAll("button").forEach(button => button.disabled = true);

    try {
        const { response, body } = await api(`/api/admin/channels/${encodeURIComponent(channelId)}`, {
            method: "PUT",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ tags })
        });

        if (!response.ok) {
            showMessage($("channelMessage"), false, body?.error ?? `Nepavyko išsaugoti (${response.status})`);
            row.querySelectorAll("button").forEach(button => button.disabled = false);
            return;
        }

        const channel = state.channels.find(channel => channel.channelId === channelId);

        if (channel)
            channel.tags = body.tags;

        showMessage($("channelMessage"), true, "Žymos išsaugotos");
    } catch {
        return;
    }

    state.editingChannelId = null;
    renderChannels();
}

async function deleteChannel(channelId) {

    const channel = state.channels.find(channel => channel.channelId === channelId);

    if (!confirm(`Ištrinti kanalą „${channel?.name ?? channelId}“?`))
        return;

    try {
        const { response, body } = await api(`/api/admin/channels/${encodeURIComponent(channelId)}`, {
            method: "DELETE"
        });

        if (!response.ok && response.status !== 404) {
            showMessage($("channelMessage"), false, body?.error ?? `Nepavyko ištrinti (${response.status})`);
            return;
        }

        showMessage($("channelMessage"), true, "Kanalas ištrintas");
    } catch {
        return;
    }

    state.channels = state.channels.filter(channel => channel.channelId !== channelId);
    renderChannels();
    loadStatus();
}

$("channelTable").addEventListener("click", event => {

    const button = event.target.closest("button[data-action]");

    if (!button)
        return;

    const row = button.closest("tr");

    switch (button.dataset.action) {
        case "edit":
            editChannel(row.dataset.id);
            break;
        case "cancel":
            state.editingChannelId = null;
            renderChannels();
            break;
        case "save":
            saveChannelTags(row);
            break;
        case "delete":
            deleteChannel(row.dataset.id);
            break;
    }
});

$("channelTable").addEventListener("keydown", event => {

    if (event.target.dataset.role !== "tags")
        return;

    if (event.key === "Enter") {
        event.preventDefault();
        saveChannelTags(event.target.closest("tr"));
    } else if (event.key === "Escape") {
        state.editingChannelId = null;
        renderChannels();
    }
});

$("channelSearch").addEventListener("input", renderChannels);

$("addChannelForm").addEventListener("submit", async event => {
    event.preventDefault();

    const message = $("channelMessage");
    const channelId = $("newChannelId").value.trim();
    const isHandle = !CHANNEL_ID_REGEX.test(channelId);

    if (isHandle && !CHANNEL_HANDLE_REGEX.test(channelId) && !CHANNEL_URL_REGEX.test(channelId)) {
        showMessage(message, false, "Įveskite kanalo ID (UC…, 24 simboliai) arba @žymę, pvz. @Ieva_yt");
        $("newChannelId").focus();
        return;
    }

    const button = $("addChannelButton");
    const buttonText = button.textContent;

    button.disabled = true;

    // looking up a @handle opens the channel page on the backend, takes a few seconds
    if (isHandle)
        button.textContent = "Ieškoma…";

    try {
        const { response, body } = await api("/api/admin/channels", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ channelId, tags: parseTags($("newChannelTags").value) })
        });

        if (!response.ok) {
            showMessage(message, false, body?.error ?? `Nepavyko pridėti (${response.status})`);
            return;
        }

        showMessage(message, true, isHandle
            ? `Kanalas pridėtas (${body?.channelId ?? "?"}), pavadinimas ir paveikslėlis atsiras jį nuskaičius`
            : "Kanalas pridėtas, pavadinimas ir paveikslėlis atsiras jį nuskaičius");

        $("newChannelId").value = "";
        $("newChannelTags").value = "";

        state.pollChannelsUntil = Date.now() + NEW_CHANNEL_POLL_MS;

        await loadChannels();
    } catch {
    } finally {
        button.disabled = false;
        button.textContent = buttonText;
    }
});

$("importButton").addEventListener("click", async () => {

    if (!confirm("Importuoti kanalus iš Google Sheets? Jau esantys kanalai nebus pakeisti."))
        return;

    const message = $("channelMessage");

    $("importButton").disabled = true;

    try {
        const { response, body } = await api("/api/admin/channels/import", { method: "POST" });

        if (!response.ok) {
            showMessage(message, false, body?.error ?? `Importuoti nepavyko (${response.status})`);
            return;
        }

        let text = `Importuota kanalų: ${body.imported}, jau buvo: ${body.existing}`;

        if (body.invalidIds.length > 0)
            text += `. Praleisti netinkami ID: ${body.invalidIds.join(", ")}`;

        showMessage(message, body.invalidIds.length === 0, text);

        await loadChannels();

        clearTimeout(state.statusTimer);
        loadStatus();
    } catch {
    } finally {
        $("importButton").disabled = false;
    }
});

// ---------- logs ----------

async function loadLogs() {

    try {
        const { body } = await api(`/api/admin/logs?afterId=${state.lastLogId}`);

        if (Array.isArray(body) && body.length > 0) {
            state.logs.push(...body);
            state.lastLogId = body[body.length - 1].id;

            if (state.logs.length > MAX_LOGS)
                state.logs.splice(0, state.logs.length - MAX_LOGS);

            renderLogs();
        }
    } catch {
        if (!dashboardVisible())
            return;
    }

    state.logTimer = setTimeout(loadLogs, 3000);
}

function logVisible(entry) {
    const minLevel = Number($("levelFilter").value);
    const search = $("logSearch").value.trim().toLowerCase();

    return (LEVELS[entry.level] ?? 0) >= minLevel
        && (search === ""
            || entry.message.toLowerCase().includes(search)
            || entry.category.toLowerCase().includes(search));
}

function renderLogs() {

    const view = $("logView");

    const visible = state.logs.filter(logVisible);

    view.innerHTML = visible
        .map(entry => {
            const time = new Date(entry.time).toLocaleTimeString("lt-LT");
            const category = entry.category.split(".").pop();

            return `
                <div class="log-line">
                    <span class="log-time">${escapeHtml(time)}</span>
                    <span class="log-level level-${escapeHtml(entry.level)}" title="${escapeHtml(entry.level)}">${escapeHtml(LEVEL_LABELS[entry.level] ?? entry.level)}</span>
                    <span class="log-message"><span class="log-category" title="${escapeHtml(entry.category)}">${escapeHtml(category)}:</span> ${escapeHtml(entry.message)}</span>
                    ${entry.exception ? `<div class="log-exception">${escapeHtml(entry.exception)}</div>` : ""}
                </div>
            `;
        })
        .join("");

    $("logCount").textContent =
        `Įrašai: ${visible.length} iš ${state.logs.length}`;

    if ($("autoScroll").checked)
        view.scrollTop = view.scrollHeight;
}

$("levelFilter").addEventListener("change", renderLogs);
$("logSearch").addEventListener("input", renderLogs);

// ---------- polling ----------

function startPolling() {
    stopPolling();
    loadStatus();
    loadLogs();
}

function stopPolling() {
    clearTimeout(state.statusTimer);
    clearTimeout(state.logTimer);
}

// an existing session cookie skips the login form
(async () => {
    try {
        const { response } = await api("/api/admin/status");

        if (response.ok)
            showDashboard();
        else
            showLogin();
    } catch {
        showLogin();
    }
})();
