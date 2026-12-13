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
                spotlightEl.innerHTML = "";
                return;
            }
            const pillar = pillarBySlug[activeFilter];
            if (!pillar) {
                spotlightEl.hidden = true;
                spotlightEl.innerHTML = "";
                return;
            }
            spotlightEl.hidden = false;
            spotlightEl.innerHTML =
                '<div>' +
                    '<div class="repo-pillar-label">' +
                        '<span class="pillar-dot" style="background:' + escapeHtml(pillar.color) + '"></span>' +
                        'Pillar Spotlight' +
                    '</div>' +
                    '<h2>' + escapeHtml(pillar.name) + '</h2>' +
                    '<p>' + escapeHtml(pillar.description) + '</p>' +
                '</div>' +
                '<div class="spotlight-media">' +
                    '<img src="' + escapeHtml(pillar.image) + '" alt="' + escapeHtml(pillar.name) + '" loading="lazy">' +
                '</div>';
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
                grid.innerHTML =
                    '<div class="repo-empty-state">' +
                        '<h3>No matching repositories</h3>' +
                        '<p class="muted">No active Glacier repositories match that filter and query.</p>' +
                        '<button type="button" class="btn btn-outline btn-clear-filters" style="margin-top: 1rem;">Reset Filters</button>' +
                    '</div>';
                const resetBtn = grid.querySelector(".btn-clear-filters");
                if (resetBtn) {
                    resetBtn.addEventListener("click", function () {
                        activeFilter = "all";
                        if (searchInput) searchInput.value = "";
                        updateQueryParam("all");
                        renderRepos();
                    });
                }
                return;
            }

            grid.innerHTML = filtered.map(function (repo) {
                const pillar = pillarBySlug[repo.pillar];
                const cloneCmd = "git clone " + repo.repo + ".git";
                return (
                    '<article class="repo-card">' +
                        '<div class="repo-card-top">' +
                            '<h3><a href="' + escapeHtml(repo.repo) + '" target="_blank" rel="noopener noreferrer">' + escapeHtml(repo.name) + '</a></h3>' +
                            '<span class="tier-badge">' + escapeHtml(repo.tier) + '</span>' +
                        '</div>' +
                        '<div class="repo-pillar-label">' +
                            '<span class="pillar-dot" style="background:' + escapeHtml(pillar ? pillar.color : "#22d3ee") + '"></span>' +
                            escapeHtml(pillar ? pillar.shortName : repo.pillar) +
                        '</div>' +
                        '<p class="repo-desc">' + escapeHtml(repo.description) + '</p>' +
                        '<div class="repo-card-foot">' +
                            '<a class="btn btn-subtle btn-sm" href="' + escapeHtml(repo.repo) + '" target="_blank" rel="noopener noreferrer">Repository</a>' +
                            '<button type="button" class="btn-copy-code" data-copy-text="' + escapeHtml(cloneCmd) + '" data-copy-label="Copied git clone for ' + escapeHtml(repo.name) + '">Copy Clone</button>' +
                        '</div>' +
                    '</article>'
                );
            }).join("");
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
