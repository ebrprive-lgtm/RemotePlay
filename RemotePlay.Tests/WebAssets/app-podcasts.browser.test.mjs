const podcastsSource = Deno.readTextFileSync(
  new URL("../../WebAssets/app-podcasts.js", import.meta.url),
);

function assert(condition, message) {
  if (!condition) throw new Error(message);
}

function assertEquals(actual, expected, message = "") {
  if (!Object.is(actual, expected)) {
    throw new Error(
      message || `Expected ${String(expected)}, got ${String(actual)}.`,
    );
  }
}

function createPodcastHarness({ storage = new Map() } = {}) {
  const requests = [];
  const root = { innerHTML: "" };
  const elements = new Map();
  const createElement = () => ({
    value: "",
    innerHTML: "",
    textContent: "",
    title: "",
    disabled: false,
    style: {},
    options: [],
    addEventListener() {},
    setAttribute() {},
    classList: { toggle() {} },
  });

  for (
    const id of [
      "pcb-search",
      "pcb-topic",
      "pcb-country",
      "pcb-topic-heart",
      "pcb-country-heart",
      "pcb-view-btn",
      "pcb-fav-pill",
      "pcb-count",
      "pcb-right",
      "view-toggle-video",
      "view-toggle-music",
      "local-podcast-prev",
      "local-podcast-next",
      "local-podcast-index",
      "local-podcast-page-status",
      "breadcrumb",
      "count-text",
      "back-button",
    ]
  ) {
    elements.set(id, createElement());
  }
  elements.set("podcasts-browser", root);

  const document = {
    getElementById: (id) => elements.get(id) ?? null,
    querySelectorAll: () => [],
  };
  const localStorage = {
    getItem: (key) => storage.get(key) ?? null,
    setItem: (key, value) => storage.set(key, String(value)),
    removeItem: (key) => storage.delete(key),
  };
  const fetch = (input, options) => {
    const url = String(input);
    if (url === "/api/podcasts/countries") {
      return Promise.resolve({
        ok: true,
        status: 200,
        json: async () => [],
      });
    }
    if (!url.startsWith("/api/podcasts/search?")) {
      throw new Error(`Unexpected podcast request: ${url}`);
    }

    requests.push({ url, signal: options?.signal ?? null });
    return new Promise((_resolve, reject) => {
      const abort = () => reject(new DOMException("Aborted", "AbortError"));
      if (options?.signal?.aborted) abort();
      else options?.signal?.addEventListener("abort", abort, { once: true });
    });
  };
  const logger = { debug() {}, error() {}, warn() {} };
  const window = {
    history: { state: null, replaceState() {} },
    location: { pathname: "/podcasts", search: "" },
  };
  const escapeHtml = (value) =>
    String(value ?? "").replace(/[&<>"']/g, (character) =>
      ({
        "&": "&amp;",
        "<": "&lt;",
        ">": "&gt;",
        '"': "&quot;",
        "'": "&#39;",
      })[character]);
  const createApp = new Function(
    "document",
    "localStorage",
    "fetch",
    "console",
    "_viewMode",
    "window",
    "currentMode",
    "esc",
    "requests",
    "elements",
    "root",
    `${podcastsSource}
return {
  init() { podcastsInit(); },
  leave() { podcastsLeaveView(); },
  pickTopic(topic) { podcastPickTopic(topic); },
  state() { return { topic: _podcastLastSearch.topic }; },
};`,
  );

  return {
    app: createApp(
      document,
      localStorage,
      fetch,
      logger,
      { podcasts: "grid" },
      window,
      "podcasts",
      escapeHtml,
      requests,
      elements,
      root,
    ),
    elements,
    requests,
    root,
  };
}

Deno.test("podcast entry renders saved recommendations and topic discovery before refresh", async () => {
  const storage = new Map([[
    "rp_podcast_directory_v1",
    JSON.stringify({
      version: 1,
      savedAt: Date.now(),
      shows: [{
        title: "Saved Discoveries",
        author: "RemotePlay",
        feedUrl: "https://podcast.test/saved.xml",
        genre: "Technology",
        country: "US",
      }],
    }),
  ]]);
  const harness = createPodcastHarness({ storage });

  try {
    harness.app.init();

    assert(
      harness.root.innerHTML.includes("Saved Discoveries"),
      "The saved podcast list should render before the network refresh resolves.",
    );
    assert(
      harness.root.innerHTML.includes("Browse by topic"),
      "The initial directory should expose topic discovery.",
    );
    assert(
      harness.requests.some(({ url }) =>
        url.startsWith("/api/podcasts/search?")
      ),
      "Directory refresh should start after the saved list is rendered.",
    );

    harness.app.pickTopic("Technology");

    assertEquals(harness.elements.get("pcb-topic").value, "Technology");
    assertEquals(harness.app.state().topic, "Technology");
    const topicRequest = harness.requests
      .map(({ url }) => new URL(url, "http://remoteplay.test"))
      .find((url) => url.searchParams.get("topic") === "Technology");
    assert(
      topicRequest,
      "Selecting a topic should issue a topic-scoped discovery request.",
    );
  } finally {
    harness.app.leave();
    await new Promise((resolve) => setTimeout(resolve, 0));
  }
});
