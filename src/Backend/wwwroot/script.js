/* ==========================================================================
   GLACIER SOFTWARE — PORTAL INTERACTIONS (v3.0)
   Vanilla ES6: Navigation drawer, accessible clipboard toast, tabs, and catalog
   ========================================================================== */

(function () {
    "use strict";

    let toastTimer = null;

    function showToast(message) {
        const toast = document.getElementById("hub-toast");
        if (!toast) return;
        toast.textContent = message;
        toast.classList.add("show");
        if (toastTimer) {
            clearTimeout(toastTimer);
        }
        toastTimer = setTimeout(function () {
            toast.classList.remove("show");
        }, 2400);
    }

    function copyText(text, label) {
        if (!text) return;
        if (navigator.clipboard && typeof navigator.clipboard.writeText === "function") {
            navigator.clipboard.writeText(text).then(function () {
                showToast(label || "Copied to clipboard");
            }).catch(function () {
                fallbackCopy(text, label);
            });
            return;
        }
        fallbackCopy(text, label);
    }

    function fallbackCopy(text, label) {
        const ta = document.createElement("textarea");
        ta.value = text;
        ta.setAttribute("readonly", "");
        ta.style.position = "fixed";
        ta.style.top = "-9999px";
        ta.style.left = "-9999px";
        document.body.appendChild(ta);
        ta.select();
        try {
            document.execCommand("copy");
            showToast(label || "Copied to clipboard");
        } catch (err) {
            showToast("Copy unavailable in this browser");
        } finally {
            document.body.removeChild(ta);
        }
    }

    function initNavigation() {
        const toggle = document.querySelector(".nav-toggle");
        const menu = document.getElementById("primary-nav-menu");
        if (!toggle || !menu) return;

        function setOpen(open) {
            menu.classList.toggle("open", open);
            toggle.setAttribute("aria-expanded", open ? "true" : "false");
        }

        toggle.addEventListener("click", function () {
            setOpen(!menu.classList.contains("open"));
        });

        document.addEventListener("keydown", function (e) {
            if (e.key === "Escape" && menu.classList.contains("open")) {
                setOpen(false);
                toggle.focus();
            }
        });

        menu.querySelectorAll("a").forEach(function (link) {
            link.addEventListener("click", function () {
                setOpen(false);
            });
        });
    }

    function initCopyButtons() {
        document.addEventListener("click", function (e) {
            const btn = e.target.closest(".btn-copy-code");
            if (!btn) return;

            const direct = btn.getAttribute("data-copy-text");
            if (direct) {
                copyText(direct, btn.getAttribute("data-copy-label") || "Copied to clipboard");
                return;
            }

            const targetId = btn.getAttribute("data-copy-target");
            if (targetId) {
                const target = document.getElementById(targetId);
                if (target) {
                    copyText(target.textContent.trim(), "Code copied to clipboard");
                }
            }
        });
    }

    function initCodeTabs() {
        const tabButtons = document.querySelectorAll("[data-code-tab]");
        if (tabButtons.length === 0) return;

        tabButtons.forEach(function (btn) {
            btn.addEventListener("click", function () {
                const group = btn.closest(".code-panel");
                if (!group) return;
                const key = btn.getAttribute("data-code-tab");

                group.querySelectorAll("[data-code-tab]").forEach(function (b) {
                    const active = b.getAttribute("data-code-tab") === key;
                    b.classList.toggle("active", active);
                    b.setAttribute("aria-selected", active ? "true" : "false");
                });

                group.querySelectorAll("[data-code-panel]").forEach(function (pane) {
                    const active = pane.getAttribute("data-code-panel") === key;
                    pane.classList.toggle("active", active);
                });

                const copyBtn = group.querySelector(".btn-copy-code[data-copy-target]");
                if (copyBtn) {
                    const activeCode = group.querySelector('[data-code-panel="' + key + '"] code');
                    if (activeCode && activeCode.id) {
                        copyBtn.setAttribute("data-copy-target", activeCode.id);
                    }
                }
            });
        });
    }

    function escapeHtml(str) {
        return String(str)
            .replace(/&/g, "&amp;")
            .replace(/</g, "&lt;")
            .replace(/>/g, "&gt;")
            .replace(/"/g, "&quot;")
            .replace(/'/g, "&#39;");
    }

    function initEcosystemCatalog() {
        const grid = document.getElementById("repo-grid");
        const searchInput = document.getElementById("repo-search-input");
        const matchCountEl = document.getElementById("repo-match-count");
        const spotlightEl = document.getElementById("pillar-spotlight");
        const filterButtons = document.querySelectorAll("button.filter-pill[data-filter]");

        if (!grid || !window.GLACIER_REPOSITORIES || !window.GLACIER_PILLARS) {
            return;
        }

        const repos = window.GLACIER_REPOSITORIES;
        const pillarBySlug = {};
        window.GLACIER_PILLARS.forEach(function (p) {
            pillarBySlug[p.slug] = p;
        });

        const params = new URLSearchParams(window.location.search);
        const initialPillar = params.get("pillar");
        let activeFilter = pillarBySlug[initialPillar] ? initialPillar : "all";

        function updateQueryParam(pillar) {
            if (!window.history || typeof window.history.replaceState !== "function") return;
            const url = new URL(window.location.href);
            if (pillar === "all") {
                url.searchParams.delete("pillar");
            } else {
                url.searchParams.set("pillar", pillar);
            }
            window.history.replaceState({}, "", url.toString());
        }

        function renderSpotlight() {
            if (!spotlightEl) return;
            if (activeFilter === "all") {
                spotlightEl.hidden = true;
                spotlightEl.replaceChildren();
                return;
            }
            const pillar = pillarBySlug[activeFilter];
            if (!pillar) {
                spotlightEl.hidden = true;
                spotlightEl.replaceChildren();
                return;
            }
            spotlightEl.hidden = false;

            const info = document.createElement("div");
            const label = document.createElement("div");
            label.className = "repo-pillar-label";
            const dot = document.createElement("span");
            dot.className = "pillar-dot";
            dot.style.background = pillar.color;
            label.append(dot, document.createTextNode("Pillar Spotlight"));

            const title = document.createElement("h2");
            title.textContent = pillar.name;
            const desc = document.createElement("p");
            desc.textContent = pillar.description;
            info.append(label, title, desc);

            const media = document.createElement("div");
            media.className = "spotlight-media";
            const img = document.createElement("img");
            img.src = pillar.image;
            img.alt = pillar.name;
            img.loading = "lazy";
            media.appendChild(img);

            spotlightEl.replaceChildren(info, media);
        }

        function renderRepos() {
            const query = searchInput ? searchInput.value.trim().toLowerCase() : "";

            const filtered = repos.filter(function (repo) {
                const matchesPillar = activeFilter === "all" || repo.pillar === activeFilter;
                if (!matchesPillar) return false;
                if (!query) return true;

                const pillar = pillarBySlug[repo.pillar];
                const haystack = (
                    repo.name + " " +
                    repo.tier + " " +
                    repo.description + " " +
                    (pillar ? pillar.name : "")
                ).toLowerCase();
                return haystack.indexOf(query) !== -1;
            });

            if (matchCountEl) {
                matchCountEl.textContent = String(filtered.length);
            }

            filterButtons.forEach(function (btn) {
                const slug = btn.getAttribute("data-filter");
                const isSelected = slug === activeFilter;
                btn.classList.toggle("active", isSelected);
                btn.setAttribute("aria-pressed", isSelected ? "true" : "false");
            });

            renderSpotlight();

            if (filtered.length === 0) {
                const empty = document.createElement("div");
                empty.className = "repo-empty-state";
                const heading = document.createElement("h3");
                heading.textContent = "No matching repositories";
                const msg = document.createElement("p");
                msg.className = "muted";
                msg.textContent = "No active Glacier repositories match that filter and query.";
                const resetBtn = document.createElement("button");
                resetBtn.type = "button";
                resetBtn.className = "btn btn-outline btn-clear-filters";
                resetBtn.style.marginTop = "1rem";
                resetBtn.textContent = "Reset Filters";
                resetBtn.addEventListener("click", function () {
                    activeFilter = "all";
                    if (searchInput) searchInput.value = "";
                    updateQueryParam("all");
                    renderRepos();
                });
                empty.append(heading, msg, resetBtn);
                grid.replaceChildren(empty);
                return;
            }

            const fragment = document.createDocumentFragment();
            filtered.forEach(function (repo) {
                const pillar = pillarBySlug[repo.pillar];
                const cloneCmd = "git clone " + repo.repo + ".git";

                const card = document.createElement("article");
                card.className = "repo-card";

                const top = document.createElement("div");
                top.className = "repo-card-top";
                const h3 = document.createElement("h3");
                const repoLink = document.createElement("a");
                repoLink.href = repo.repo;
                repoLink.target = "_blank";
                repoLink.rel = "noopener noreferrer";
                repoLink.textContent = repo.name;
                h3.appendChild(repoLink);
                const badge = document.createElement("span");
                badge.className = "tier-badge";
                badge.textContent = repo.tier;
                top.append(h3, badge);

                const label = document.createElement("div");
                label.className = "repo-pillar-label";
                const dot = document.createElement("span");
                dot.className = "pillar-dot";
                dot.style.background = pillar ? pillar.color : "#22d3ee";
                label.append(dot, document.createTextNode(pillar ? pillar.shortName : repo.pillar));

                const desc = document.createElement("p");
                desc.className = "repo-desc";
                desc.textContent = repo.description;

                const foot = document.createElement("div");
                foot.className = "repo-card-foot";
                const footLink = document.createElement("a");
                footLink.className = "btn btn-subtle btn-sm";
                footLink.href = repo.repo;
                footLink.target = "_blank";
                footLink.rel = "noopener noreferrer";
                footLink.textContent = "Repository";
                const copyBtn = document.createElement("button");
                copyBtn.type = "button";
                copyBtn.className = "btn-copy-code";
                copyBtn.setAttribute("data-copy-text", cloneCmd);
                copyBtn.setAttribute("data-copy-label", "Copied git clone for " + repo.name);
                copyBtn.textContent = "Copy Clone";
                foot.append(footLink, copyBtn);

                card.append(top, label, desc, foot);
                fragment.appendChild(card);
            });
            grid.replaceChildren(fragment);
        }

        filterButtons.forEach(function (btn) {
            btn.addEventListener("click", function () {
                activeFilter = btn.getAttribute("data-filter") || "all";
                updateQueryParam(activeFilter);
                renderRepos();
            });
        });

        if (searchInput) {
            searchInput.addEventListener("input", renderRepos);
            searchInput.addEventListener("keydown", function (e) {
                if (e.key === "Escape" && searchInput.value) {
                    searchInput.value = "";
                    renderRepos();
                }
            });
        }

        renderRepos();
    }

    document.addEventListener("DOMContentLoaded", function () {
        initNavigation();
        initCopyButtons();
        initCodeTabs();
        initEcosystemCatalog();
    });
})();
