const storageKey = "slipmat-companion-onboarding-v1";

function setupCopyButtons() {
  for (const button of document.querySelectorAll("[data-copy]")) {
    const status = document.createElement("span");
    status.setAttribute("role", "status");
    button.parentElement.after(status);
    button.addEventListener("click", async (event) => {
      event.preventDefault();
      const value = button.getAttribute("data-copy");
      if (!value) return;
      if (button.getAttribute("aria-busy") === "true") return;
      button.setAttribute("aria-busy", "true");
      status.textContent = "";
      try {
        await navigator.clipboard.writeText(value);
        status.textContent = "Repository URL copied.";
      } catch {
        const code = button.parentElement.querySelector("code");
        if (code) window.getSelection()?.selectAllChildren(code);
        status.textContent = "Clipboard unavailable. Copy the repository URL manually.";
      } finally {
        button.removeAttribute("aria-busy");
      }
    });
  }
}

function setupChecklist() {
  const checks = Array.from(document.querySelectorAll("[data-step]"));
  if (checks.length === 0) return;

  try {
    const saved = JSON.parse(localStorage.getItem(storageKey) ?? "{}");
    for (const check of checks) {
      check.checked = Boolean(saved[check.dataset.step ?? ""]);
    }
  } catch {
    // Storage can be blocked even for reads. The checklist still works in memory.
  }

  for (const check of checks) {
    check.addEventListener("change", () => {
      const state = Object.fromEntries(
        checks.map((item) => [item.dataset.step, item.checked]),
      );
      try {
        localStorage.setItem(storageKey, JSON.stringify(state));
      } catch {
        // Keep the native checkboxes usable when storage is full or disabled.
      }
    });
  }
}

setupCopyButtons();
setupChecklist();
