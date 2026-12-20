// The layout editor of a status page (0.9.0, STATUS-PAGES.md §6). This script only says what was dropped where; the server changes the
// layout and renders it. A row is dropped before or after another one (its upper or lower part), or in the middle of it to make a bundle.

const MARKS = ["drop-before", "drop-after", "drop-onto", "drop-into"];

export function attach(root, dotnet) {
  let dragged = null;
  let marked = null;

  function mark(element, name) {
    if (marked) {
      marked.classList.remove(...MARKS);
    }

    marked = element;
    marked?.classList.add(name);
  }

  function target(event) {
    const section = event.target.closest("[data-section]");
    if (!section || !root.contains(section)) {
      return null;
    }

    const index = Number(section.dataset.section);
    const tile = event.target.closest("[data-tile]");
    if (!tile) {
      return { section: index, before: null, onto: null, element: section, mark: "drop-into" };
    }

    if (tile.dataset.tile === dragged.id && !dragged.member) {
      return null;
    }

    // Only the first row of a tile counts for before and after; the members of a bundle below it always mean "into this bundle".
    const rect = (tile.querySelector("[data-tile-row]") ?? tile).getBoundingClientRect();
    const part = (event.clientY - rect.top) / rect.height;
    if (part < 0.3) {
      return { section: index, before: tile.dataset.tile, onto: null, element: tile, mark: "drop-before" };
    }

    if (part > 0.7 && !tile.querySelector("[data-member]")) {
      const next = tile.nextElementSibling?.dataset.tile ?? null;
      return { section: index, before: next, onto: null, element: tile, mark: "drop-after" };
    }

    return { section: index, before: null, onto: tile.dataset.tile, element: tile, mark: "drop-onto" };
  }

  function onDragStart(event) {
    const row = event.target.closest?.("[data-drag]");
    if (!row) {
      return;
    }

    dragged = { id: row.dataset.drag, member: row.hasAttribute("data-member") };
    event.dataTransfer.setData("application/x-fleeto-component", dragged.id);
    event.dataTransfer.effectAllowed = "move";
  }

  function onDragOver(event) {
    if (!dragged) {
      return;
    }

    const found = target(event);
    mark(found?.element ?? null, found?.mark);
    if (found) {
      event.preventDefault();
      event.dataTransfer.dropEffect = "move";
    }
  }

  function onDrop(event) {
    if (!dragged) {
      return;
    }

    event.preventDefault();
    const found = target(event);
    const { id, member } = dragged;
    onDragEnd();
    if (found) {
      dotnet.invokeMethodAsync("Dropped", id, member, found.section, found.before, found.onto).catch(() => { });
    }
  }

  function onDragEnd() {
    mark(null);
    dragged = null;
  }

  root.addEventListener("dragstart", onDragStart);
  root.addEventListener("dragover", onDragOver);
  root.addEventListener("drop", onDrop);
  root.addEventListener("dragend", onDragEnd);
  return {
    dispose() {
      root.removeEventListener("dragstart", onDragStart);
      root.removeEventListener("dragover", onDragOver);
      root.removeEventListener("drop", onDrop);
      root.removeEventListener("dragend", onDragEnd);
    }
  };
}

// The preview: the page itself in a frame that runs no script, as wide as the screen it stands for and scaled to the room there is.
export function preview(holder, frame) {
  let width = 1200;

  function fit() {
    const page = frame.contentDocument?.documentElement;
    if (!page || holder.clientWidth === 0) {
      return;
    }

    const scale = Math.min(1, holder.clientWidth / width);
    frame.style.width = `${width}px`;
    frame.style.transform = `scale(${scale})`;
    frame.style.height = "0";
    const height = page.scrollHeight;
    frame.style.height = `${height}px`;
    // A scaled frame keeps the room of its full size: the negative margins give it back.
    frame.style.marginBottom = `${height * (scale - 1)}px`;
    frame.style.marginRight = `${width * (scale - 1)}px`;
  }

  const observer = new ResizeObserver(fit);
  observer.observe(holder);
  frame.addEventListener("load", fit);
  return {
    show(html, wanted) {
      width = wanted;
      if (frame.srcdoc === html) {
        fit();
      } else {
        frame.srcdoc = html;
      }
    },
    dispose() {
      observer.disconnect();
      frame.removeEventListener("load", fit);
    }
  };
}
