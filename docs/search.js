/* Stationeers Kits: local static documentation search (no external dependencies, file:// safe). */
(function () {
	"use strict";

	function scoreEntry(entry, query, tokens) {
		var title = entry.title.toLowerCase();
		var summary = entry.summary.toLowerCase();
		var page = entry.page.toLowerCase();
		var haystack = title + " " + summary + " " + page;

		for (var i = 0; i < tokens.length; i++) {
			if (haystack.indexOf(tokens[i]) === -1) {
				return 0;
			}
		}

		if (title === query) return 100;
		if (title.indexOf(query) === 0) return 80;
		if (title.indexOf(query) !== -1) return 60;
		var titleHits = 0;
		for (var j = 0; j < tokens.length; j++) {
			if (title.indexOf(tokens[j]) !== -1) titleHits++;
		}
		return 20 + titleHits * 10;
	}

	function initSearch() {
		var index = window.DOCS_INDEX;
		var headerInner = document.querySelector(".header-inner");
		if (!Array.isArray(index) || index.length === 0 || !headerInner) {
			return;
		}

		var container = document.createElement("search");
		container.className = "site-search";

		var label = document.createElement("label");
		label.className = "visually-hidden";
		label.setAttribute("for", "docs-search-input");
		label.textContent = "Search documentation";

		var input = document.createElement("input");
		input.id = "docs-search-input";
		input.type = "search";
		input.placeholder = "Search docs\u2026 (/)";
		input.setAttribute("role", "combobox");
		input.setAttribute("aria-autocomplete", "list");
		input.setAttribute("autocomplete", "off");
		input.setAttribute("spellcheck", "false");
		input.setAttribute("aria-expanded", "false");
		input.setAttribute("aria-controls", "docs-search-results");

		var status = document.createElement("span");
		status.className = "visually-hidden";
		status.setAttribute("aria-live", "polite");
		status.setAttribute("aria-atomic", "true");

		var list = document.createElement("ul");
		list.id = "docs-search-results";
		list.className = "search-results";
		list.setAttribute("role", "listbox");
		list.setAttribute("aria-label", "Search results");
		list.hidden = true;

		container.appendChild(label);
		container.appendChild(input);
		container.appendChild(status);
		container.appendChild(list);
		headerInner.appendChild(container);

		var activeIndex = -1;
		var currentLinks = [];
		var announceTimer = 0;

		function announce(text) {
			window.clearTimeout(announceTimer);
			announceTimer = window.setTimeout(function () {
				status.textContent = text;
			}, 250);
		}

		function closeResults() {
			list.hidden = true;
			input.setAttribute("aria-expanded", "false");
			input.removeAttribute("aria-activedescendant");
			activeIndex = -1;
		}

		function setActive(nextIndex) {
			if (currentLinks.length === 0) return;
			if (activeIndex >= 0 && activeIndex < currentLinks.length) {
				currentLinks[activeIndex].removeAttribute("aria-selected");
			}
			activeIndex = (nextIndex + currentLinks.length) % currentLinks.length;
			var el = currentLinks[activeIndex];
			el.setAttribute("aria-selected", "true");
			input.setAttribute("aria-activedescendant", el.id);
			el.scrollIntoView({ block: "nearest" });
		}

		function render(rawQuery) {
			var query = rawQuery.trim().toLowerCase();
			list.textContent = "";
			currentLinks = [];
			activeIndex = -1;
			input.removeAttribute("aria-activedescendant");

			if (!query) {
				closeResults();
				announce("");
				return;
			}

			var tokens = query.split(/\s+/).filter(Boolean);
			var matches = [];
			for (var i = 0; i < index.length; i++) {
				var s = scoreEntry(index[i], query, tokens);
				if (s > 0) {
					matches.push({ entry: index[i], score: s });
				}
			}

			matches.sort(function (a, b) {
				return b.score - a.score || a.entry.title.length - b.entry.title.length;
			});

			var top = matches.slice(0, 12);
			if (top.length === 0) {
				var empty = document.createElement("li");
				empty.className = "search-empty";
				empty.textContent = "No matches.";
				list.appendChild(empty);
				announce("No documentation matches.");
			} else {
				for (var k = 0; k < top.length; k++) {
					var item = top[k].entry;
					var li = document.createElement("li");
					li.setAttribute("role", "none");

					var a = document.createElement("a");
					a.id = "docs-search-opt-" + k;
					a.setAttribute("role", "option");
					a.href = item.href;

					var head = document.createElement("span");
					head.className = "search-result-head";

					var title = document.createElement("span");
					title.className = "search-result-title";
					title.textContent = item.title;

					var page = document.createElement("span");
					page.className = "search-result-page";
					page.textContent = item.page;

					head.appendChild(title);
					head.appendChild(page);
					a.appendChild(head);

					if (item.summary) {
						var desc = document.createElement("span");
						desc.className = "search-result-summary";
						desc.textContent = item.summary;
						a.appendChild(desc);
					}

					a.addEventListener("click", closeResults);
					li.appendChild(a);
					list.appendChild(li);
					currentLinks.push(a);
				}
				announce(matches.length + (matches.length === 1 ? " match." : " matches."));
			}

			list.hidden = false;
			input.setAttribute("aria-expanded", "true");
		}

		input.addEventListener("input", function () {
			render(input.value);
		});

		input.addEventListener("focus", function () {
			if (input.value.trim()) {
				render(input.value);
			}
		});

		input.addEventListener("keydown", function (e) {
			if (e.isComposing || e.keyCode === 229) {
				return;
			}
			if (e.key === "Escape") {
				closeResults();
				input.blur();
			} else if (e.key === "ArrowDown" && !list.hidden) {
				e.preventDefault();
				setActive(activeIndex + 1);
			} else if (e.key === "ArrowUp" && !list.hidden) {
				e.preventDefault();
				setActive(activeIndex < 0 ? currentLinks.length - 1 : activeIndex - 1);
			} else if (e.key === "Enter" && !list.hidden && currentLinks.length > 0) {
				e.preventDefault();
				var target = currentLinks[activeIndex >= 0 ? activeIndex : 0];
				target.click();
			}
		});

		document.addEventListener("click", function (e) {
			if (!container.contains(e.target)) {
				closeResults();
			}
		});

		document.addEventListener("keydown", function (e) {
			var tag = e.target && e.target.tagName ? e.target.tagName.toLowerCase() : "";
			var isTyping = tag === "input" || tag === "textarea" || (e.target && e.target.isContentEditable);
			if ((e.key === "k" && (e.ctrlKey || e.metaKey)) || (e.key === "/" && !isTyping && !e.ctrlKey && !e.metaKey && !e.altKey)) {
				e.preventDefault();
				input.focus();
				input.select();
			}
		});
	}

	document.addEventListener("DOMContentLoaded", initSearch);
})();
