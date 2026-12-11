// Lithuanian alphabet order, numbers compared by value
const nameCollator =
    new Intl.Collator("lt", { sensitivity: "base", numeric: true });

const SORTS = ["name", "name-desc", "upload", "upload-asc"];
const SORT_STORAGE_KEY = "channelSort";

const relativeTime =
    new Intl.RelativeTimeFormat("lt", { numeric: "auto" });

const dateFormat =
    new Intl.DateTimeFormat("lt", { dateStyle: "long", timeStyle: "short" });

const state = {
    channels: [],
    search: "",
    selectedTags: new Set(),
    sort: loadSort(),
    loaded: false
};

// ---------- helpers ----------

function escapeHtml(value) {
    return String(value ?? "")
        .replaceAll("&", "&amp;")
        .replaceAll("<", "&lt;")
        .replaceAll(">", "&gt;")
        .replaceAll('"', "&quot;")
        .replaceAll("'", "&#39;");
}

// case and diacritics insensitive, so "zaidimai" finds "žaidimai"
function normalize(value) {
    return String(value ?? "")
        .normalize("NFD")
        .replace(/\p{Diacritic}/gu, "")
        .toLowerCase();
}

// Lithuanian noun form for a number: 1 kanalas, 2 kanalai, 10 kanalų
function pluralLt(count, one, few, many) {
    const mod10 = count % 10;
    const mod100 = count % 100;

    if (mod10 === 1 && mod100 !== 11)
        return one;

    if (mod10 >= 2 && (mod100 < 11 || mod100 > 19))
        return few;

    return many;
}

// the last chosen sort is remembered in this browser
function loadSort() {
    try {
        const saved = localStorage.getItem(SORT_STORAGE_KEY);

        if (SORTS.includes(saved))
            return saved;
    } catch {
    }

    return "name";
}

function saveSort(sort) {
    try {
        localStorage.setItem(SORT_STORAGE_KEY, sort);
    } catch {
    }
}

// milliseconds, or null when the channel has no known upload
function uploadTime(channel) {
    const time = channel.lastUploadAt ? Date.parse(channel.lastUploadAt) : NaN;

    return Number.isNaN(time) ? null : time;
}

// "prieš 3 dienas", "vakar", "prieš 2 mėnesius"
function formatRelative(time) {
    const seconds = Math.round((time - Date.now()) / 1000);

    const units = [
        ["year", 365 * 24 * 3600],
        ["month", 30 * 24 * 3600],
        ["week", 7 * 24 * 3600],
        ["day", 24 * 3600],
        ["hour", 3600],
        ["minute", 60]
    ];

    for (const [unit, size] of units)
        if (Math.abs(seconds) >= size)
            return relativeTime.format(Math.round(seconds / size), unit);

    return relativeTime.format(0, "minute");
}

function compareChannels(a, b) {

    const byName = nameCollator.compare(a.name, b.name);

    if (state.sort === "name")
        return byName;

    if (state.sort === "name-desc")
        return -byName;

    const timeA = uploadTime(a);
    const timeB = uploadTime(b);

    // channels without a known upload always go last, by name
    if (timeA === null || timeB === null)
        return (timeA === null) - (timeB === null) || byName;

    return (state.sort === "upload" ? timeB - timeA : timeA - timeB) || byName;
}

// ---------- YouTuber of the day ----------

// the day turns at midnight in Lithuania for everyone, wherever the visitor is
const dayFormat =
    new Intl.DateTimeFormat("en-CA", { timeZone: "Europe/Vilnius", year: "numeric", month: "2-digit", day: "2-digit" });

// "2026-12-11"
function todayKey() {
    return dayFormat.format(new Date());
}

// FNV-1a, 32 bit: small, stable and the same in every browser
function hash32(text) {
    let hash = 0x811c9dc5;

    for (let i = 0; i < text.length; i++) {
        hash ^= text.charCodeAt(i);
        hash = Math.imul(hash, 0x01000193);
    }

    return hash >>> 0;
}

// every channel gets a score from the date and its id, the highest wins.
// Same pick for everyone on the same day, whatever order the list comes in,
// and adding or removing another channel only changes the pick if that channel is the winner
function dailyChannel(channels, day) {

    let best = null;
    let bestScore = -1;

    for (const channel of channels) {
        const score = hash32(`${day}|${channel.channelId}`);

        if (score > bestScore || (score === bestScore && channel.channelId < best.channelId)) {
            best = channel;
            bestScore = score;
        }
    }

    return best;
}

let dailyPickDay = null;

function renderDailyPick() {

    const section =
        document.getElementById("dailyPick");

    dailyPickDay = todayKey();

    const channel =
        dailyChannel(state.channels, dailyPickDay);

    if (!channel) {
        section.innerHTML = "";
        section.classList.add("d-none");
        return;
    }

    const url =
        `https://www.youtube.com/channel/${encodeURIComponent(channel.channelId)}`;

    section.innerHTML = `
        <a href="${url}" target="_blank" rel="noopener" class="daily-pick-link">
            <img src="${escapeHtml(channel.iconUrl)}"
                 alt=""
                 referrerpolicy="no-referrer"
                 class="daily-pick-avatar">
            <span class="min-w-0">
                <span id="dailyPickTitle" class="daily-pick-label">Dienos YouTuberis</span>
                <span class="daily-pick-name">${escapeHtml(channel.name)}</span>
            </span>
        </a>
    `;

    section.classList.remove("d-none");
}

// a page left open overnight moves on to the next day's pick
setInterval(() => {
    if (state.channels.length > 0 && todayKey() !== dailyPickDay)
        renderDailyPick();
}, 60 * 1000);

// ---------- data ----------

async function loadChannels() {

    let data;

    try {
        const response =
            await fetch("/api/channels");

        data =
            await response.json();
    } catch {
        // backend not reachable yet, try again shortly
        setTimeout(loadChannels, 3000);
        return;
    }

    state.loaded = true;

    document.getElementById("summary").textContent =
        `${data.totalChannels} ${pluralLt(data.totalChannels, "kanalas", "kanalai", "kanalų")}`;

    renderProgress(data);

    const channels = data.channels;

    // skip re-rendering when nothing changed between polls, a rescrape can change names and upload dates
    const changed =
        channels.length !== state.channels.length
        || channels.some((channel, i) => {
            const previous = state.channels[i];

            return channel.channelId !== previous.channelId
                || channel.name !== previous.name
                || channel.iconUrl !== previous.iconUrl
                || channel.lastUploadAt !== previous.lastUploadAt
                || channel.tags.join("\n") !== previous.tags.join("\n");
        });

    if (changed) {
        state.channels = channels;
        renderDailyPick();
        renderTags();
        renderChannels();
    } else if (state.channels.length === 0) {
        renderChannels();
    }

    const neverRefreshed =
        new Date(data.lastRefresh).getUTCFullYear() < 2000;

    // keep pulling channels scraped so far until the refresh is done
    if (data.isRefreshing || neverRefreshed)
        setTimeout(loadChannels, 3000);
}

// ---------- rendering ----------

function renderProgress(data) {

    const progress =
        document.getElementById("progress");

    if (!data.isRefreshing) {
        progress.innerHTML = "";
        return;
    }

    const { scraped, total } = data.progress;

    const percent =
        total > 0 ? Math.round(scraped / total * 100) : 0;

    progress.innerHTML = `
        <div class="container pb-3">
            <div class="d-flex justify-content-between small text-body-secondary mb-1">
                <span>Renkami kanalų duomenys...</span>
                <span>Surinkta ${scraped} / ${total}</span>
            </div>
            <div class="progress" role="progressbar" aria-valuenow="${percent}" aria-valuemin="0" aria-valuemax="100">
                <div class="progress-bar progress-bar-striped progress-bar-animated"></div>
            </div>
        </div>
    `;

    // set from script, the content security policy blocks inline style attributes
    progress.querySelector(".progress-bar").style.width = `${percent}%`;
}

function renderTags() {

    const counts = new Map();

    for (const channel of state.channels)
        for (const tag of channel.tags)
            counts.set(tag, (counts.get(tag) ?? 0) + 1);

    // selected tags stay visible even if no channel has them right now
    for (const tag of state.selectedTags)
        if (!counts.has(tag))
            counts.set(tag, 0);

    const tags = [...counts.entries()]
        .sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0], "lt"));

    document.getElementById("tags").innerHTML = tags
        .map(([tag, count]) => {
            const active = state.selectedTags.has(tag);

            return `
                <button type="button"
                        class="btn tag-chip ${active ? "active" : ""}"
                        data-tag="${escapeHtml(tag)}"
                        aria-pressed="${active}">
                    ${escapeHtml(tag)}<span class="count">${count}</span>
                </button>
            `;
        })
        .join("");

    document.getElementById("clearFilters").classList.toggle(
        "d-none", state.selectedTags.size === 0 && state.search === "");
}

// search and categories first, then the chosen order
function filteredChannels() {

    const search = normalize(state.search.trim());

    return state.channels
        .filter(channel =>
            // a channel must have every selected category
            [...state.selectedTags].every(tag => channel.tags.includes(tag))
            && (search === "" || normalize(channel.name).includes(search)))
        .sort(compareChannels);
}

function renderChannels() {

    const channels = filteredChannels();

    let html = "";

    for (const channel of channels) {

        const url =
            `https://www.youtube.com/channel/${encodeURIComponent(channel.channelId)}`;

        const tags = channel.tags
            .map(tag => `
                <button type="button"
                        class="channel-tag ${state.selectedTags.has(tag) ? "active" : ""}"
                        data-tag="${escapeHtml(tag)}">${escapeHtml(tag)}</button>
            `)
            .join("");

        const time = uploadTime(channel);

        const upload = time === null
            ? ""
            : `
                <div class="small text-body-secondary mb-2" title="${escapeHtml(dateFormat.format(time))}">
                    Paskutinis įkėlimas: <time datetime="${escapeHtml(channel.lastUploadAt)}">${escapeHtml(formatRelative(time))}</time>
                </div>
            `;

        html += `
        <div class="col">
            <div class="card channel-card">
                <div class="card-body d-flex gap-3">
                    <a href="${url}" target="_blank" rel="noopener">
                        <img src="${escapeHtml(channel.iconUrl)}"
                             alt=""
                             loading="lazy"
                             referrerpolicy="no-referrer"
                             class="channel-avatar">
                    </a>

                    <div class="min-w-0 flex-grow-1">
                        <a href="${url}" target="_blank" rel="noopener"
                           class="channel-name mb-1">${escapeHtml(channel.name)}</a>
                        ${upload}
                        <div class="d-flex flex-wrap gap-1">${tags}</div>
                    </div>
                </div>
            </div>
        </div>
    `;
    }

    document.getElementById("channels").innerHTML = html;

    const filtering =
        state.selectedTags.size > 0 || state.search.trim() !== "";

    document.getElementById("resultInfo").textContent =
        filtering
            ? `Rodomi kanalai: ${channels.length} iš ${state.channels.length}`
            : "";

    const empty =
        document.getElementById("empty");

    if (channels.length === 0) {
        empty.textContent =
            state.channels.length === 0
                ? (state.loaded ? "Kanalų dar nėra – jie atsiras čia, kai tik bus surinkti." : "Įkeliami kanalai...")
                : "Pagal paiešką kanalų nerasta.";

        empty.classList.remove("d-none");
    } else {
        empty.classList.add("d-none");
    }
}

// ---------- filters ----------

function toggleTag(tag) {

    if (state.selectedTags.has(tag))
        state.selectedTags.delete(tag);
    else
        state.selectedTags.add(tag);

    renderTags();
    renderChannels();
}

// tag chips in the filter bar and on cards both toggle the filter
document.addEventListener("click", event => {
    const button = event.target.closest("[data-tag]");

    if (button)
        toggleTag(button.dataset.tag);
});

document.getElementById("search").addEventListener("input", event => {
    state.search = event.target.value;
    renderTags();
    renderChannels();
});

const sortSelect = document.getElementById("sort");

sortSelect.value = state.sort;

sortSelect.addEventListener("change", event => {
    state.sort = SORTS.includes(event.target.value) ? event.target.value : "name";
    saveSort(state.sort);
    renderChannels();
});

document.getElementById("clearFilters").addEventListener("click", () => {
    state.selectedTags.clear();
    state.search = "";
    document.getElementById("search").value = "";
    renderTags();
    renderChannels();
});

renderChannels();
loadChannels();
