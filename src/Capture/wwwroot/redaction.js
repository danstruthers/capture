// Redactions over one tile's picture: the ones the capture client has (state.privacy.redactions),
// and the one being drawn. Each is a box in desktop pixels; the layer puts it over the part of the
// picture it covers, however the picture is fitted into the tile and zoomed.
//
// The layer only draws boxes and reports what the mouse does to them; the page decides what that
// means (see the handlers) and draws every layer again from its own state.

const HANDLE_EDGES = ['nw', 'n', 'ne', 'e', 'se', 's', 'sw', 'w'];

/** The smallest box the capture client takes, in desktop pixels (Privacy.MinSize). */
export const MIN_REDACTION_SIZE = 4;

export class RedactionLayer {
  /**
   * @param {HTMLElement} view the tile's view: the picture's frame, which zooms
   * @param {object} handlers
   *   draw(rect)          a box is being drawn: rect so far, desktop pixels
   *   change(key, rect)   a box is being moved or resized
   *   done(key)           the mouse let go of a box drawn, moved or resized
   *   select(key)         a box was clicked
   *   remove(key)         its bin was clicked
   *   apply(), cancel()   the drawn box's buttons
   *   locate(event)       optional: where the pointer is on the desktop, over whichever tile it is (see pointOnDesktop)
   *   bounds()            optional: the desktop captured, {left, top, width, height}: a moved box stays in it
   */
  constructor(view, handlers) {
    this.view = view;
    this.handlers = handlers;
    this.area = null;     // the tile's part of the desktop: {left, top, width, height}
    this.aspect = 16 / 9; // the picture's shape, for where it sits in the view
    this.zoom = { scale: 1, x: 0, y: 0 };
    this.gesture = null;
    this.drawing = false;
    this.boxes = new Map(); // key -> element

    this.overlay = document.createElement('div');
    this.overlay.className = 'tile-overlay';
    this.picture = document.createElement('div');
    this.picture.className = 'tile-picture';
    this.overlay.append(this.picture);
    view.append(this.overlay);

    this.overlay.addEventListener('pointerdown', (event) => this.onPointerDown(event));
    this.overlay.addEventListener('pointermove', (event) => this.onPointerMove(event));
    this.overlay.addEventListener('pointerup', (event) => this.onPointerUp(event));
    this.overlay.addEventListener('pointercancel', (event) => this.onPointerUp(event));
    this.resizeObserver = new ResizeObserver(() => this.place());
    this.resizeObserver.observe(view);
  }

  /** The tile's part of the desktop and the picture's shape. */
  setArea(area, aspect) {
    this.area = area;
    this.aspect = aspect;
    this.place();
  }

  /** Follows the picture's zoom: the boxes move with it, but keep their buttons' size. */
  setZoom(scale, x, y) {
    this.zoom = { scale, x, y };
    this.place();
  }

  /** Puts the picture box where the picture is: fitted into the view (object-fit: contain), then zoomed. */
  place() {
    const width = this.view.clientWidth;
    const height = this.view.clientHeight;
    if (width === 0 || height === 0) {
      return;
    }
    let w = width;
    let h = height;
    if (width / height > this.aspect) {
      w = height * this.aspect;
    } else {
      h = width / this.aspect;
    }
    const { scale, x, y } = this.zoom;
    Object.assign(this.picture.style, {
      left: `${x + ((width - w) / 2) * scale}px`,
      top: `${y + ((height - h) / 2) * scale}px`,
      width: `${w * scale}px`,
      height: `${h * scale}px`,
    });
  }

  /**
   * Draws the boxes.
   * @param {{key: string, rect: object, kind: string, look: string, label: string, fixed: boolean, fixedBecause?: string, selected: boolean, draft: boolean}[]} boxes
   * @param {boolean} editable whether this window may change redactions
   * @param {boolean} drawing whether dragging over the picture draws a new box
   */
  render(boxes, editable, drawing) {
    this.drawing = editable && drawing;
    this.overlay.classList.toggle('drawing', this.drawing);
    this.overlay.classList.toggle('editable', editable);
    const area = this.area;
    const shown = new Set();
    for (const box of area ? boxes : []) {
      const { rect } = box;
      // Only the part on this tile's picture.
      const left = Math.max(rect.left, area.left);
      const top = Math.max(rect.top, area.top);
      const right = Math.min(rect.left + rect.width, area.left + area.width);
      const bottom = Math.min(rect.top + rect.height, area.top + area.height);
      if (right <= left || bottom <= top) {
        continue;
      }
      shown.add(box.key);
      let element = this.boxes.get(box.key);
      if (!element || element.dataset.draft !== String(box.draft)) {
        element?.remove();
        element = this.createBox(box);
        this.boxes.set(box.key, element);
        this.picture.append(element);
      }
      element.dataset.kind = box.kind;
      element.dataset.look = box.look;
      element.dataset.fixed = box.fixed;
      element.dataset.selected = box.selected;
      element.querySelector('.redaction-label').textContent = box.label;
      element.title = box.fixed ? box.fixedBecause ?? 'Always redacted (set in the capture client\'s options)' : box.draft ? '' : 'Click to select; drag to move; drag a corner to resize';
      Object.assign(element.style, {
        left: `${((left - area.left) / area.width) * 100}%`,
        top: `${((top - area.top) / area.height) * 100}%`,
        width: `${((right - left) / area.width) * 100}%`,
        height: `${((bottom - top) / area.height) * 100}%`,
      });
    }
    for (const [key, element] of this.boxes) {
      if (!shown.has(key)) {
        element.remove();
        this.boxes.delete(key);
      }
    }
  }

  createBox(box) {
    const element = document.createElement('div');
    element.className = 'redaction';
    element.dataset.key = box.key;
    element.dataset.draft = box.draft;

    const label = document.createElement('span');
    label.className = 'redaction-label';
    element.append(label);

    for (const edge of HANDLE_EDGES) {
      const handle = document.createElement('span');
      handle.className = 'redaction-handle';
      handle.dataset.edge = edge;
      element.append(handle);
    }

    if (box.draft) {
      const actions = document.createElement('div');
      actions.className = 'redaction-actions';
      actions.append(
        button('Redact', 'redaction-apply primary', 'Hide this area in the recording and the stream (Enter)', () => this.handlers.apply()),
        button('Cancel', 'redaction-cancel', 'Forget this box (Esc)', () => this.handlers.cancel()));
      element.append(actions);
    } else {
      const remove = button('', 'redaction-remove', 'Stop redacting this area (Delete)', () => this.handlers.remove(box.key));
      remove.setAttribute('aria-label', 'Remove redaction');
      remove.innerHTML = BIN_ICON;
      element.append(remove);
    }
    return element;
  }

  /**
   * Where the pointer is on the desktop, in desktop pixels. A drag can go on over another screen's
   * tile (the page says which: handlers.locate); without one, the point is kept on this tile.
   */
  toDesktop(event) {
    return this.handlers.locate?.(event) ?? this.desktopPoint(event.clientX, event.clientY, this.visibleBounds());
  }

  /** The part of the picture that can be seen (when zoomed, the picture is larger than the view), in page pixels; null with no area yet. */
  visibleBounds() {
    if (!this.area) {
      return null;
    }
    const picture = this.picture.getBoundingClientRect();
    const view = this.view.getBoundingClientRect();
    const left = Math.max(picture.left, view.left);
    const top = Math.max(picture.top, view.top);
    const right = Math.min(picture.right, view.right);
    const bottom = Math.min(picture.bottom, view.bottom);
    return right > left && bottom > top ? { left, top, right, bottom } : null;
  }

  /** The desktop point at page point (x, y), kept within `within` (page pixels: what can be seen of the picture; null for anywhere). */
  desktopPoint(x, y, within) {
    const picture = this.picture.getBoundingClientRect();
    const cx = within ? Math.min(within.right, Math.max(within.left, x)) : x;
    const cy = within ? Math.min(within.bottom, Math.max(within.top, y)) : y;
    return {
      x: this.area.left + ((cx - picture.left) / picture.width) * this.area.width,
      y: this.area.top + ((cy - picture.top) / picture.height) * this.area.height,
    };
  }

  onPointerDown(event) {
    if (event.button !== 0 || !this.area || event.target.closest('button')) {
      return;
    }
    const element = event.target.closest('.redaction');
    const key = element?.dataset.key;
    const editable = this.overlay.classList.contains('editable');
    if (element && editable && element.dataset.fixed !== 'true') {
      event.stopPropagation(); // not a drag of the zoomed picture
      event.preventDefault();
      this.handlers.select(key);
      const edge = event.target.dataset.edge ?? null;
      this.begin(event, { kind: edge ? 'resize' : 'move', key, edge, from: this.toDesktop(event), rect: this.rectOf(key) });
    } else if (this.drawing) {
      event.stopPropagation();
      event.preventDefault();
      const from = this.toDesktop(event);
      this.begin(event, { kind: 'draw', key: 'draft', from });
    } else if (element) {
      this.handlers.select(key);
    } else {
      this.handlers.select(null);
    }
  }

  begin(event, gesture) {
    this.gesture = { ...gesture, id: event.pointerId };
    this.overlay.setPointerCapture(event.pointerId);
  }

  onPointerMove(event) {
    const gesture = this.gesture;
    if (gesture?.id !== event.pointerId) {
      return;
    }
    const at = this.toDesktop(event);
    if (gesture.kind === 'draw') {
      this.handlers.draw(normalize(gesture.from.x, gesture.from.y, at.x, at.y));
      return;
    }
    const { rect } = gesture;
    if (!rect) {
      return;
    }
    const dx = at.x - gesture.from.x;
    const dy = at.y - gesture.from.y;
    if (gesture.kind === 'move') {
      // Kept on the desktop whole: moved to its edge, it stops there rather than being cut.
      const limits = this.handlers.bounds?.() ?? null;
      let left = Math.round(rect.left + dx);
      let top = Math.round(rect.top + dy);
      if (limits) {
        left = Math.min(Math.max(left, limits.left), limits.left + limits.width - rect.width);
        top = Math.min(Math.max(top, limits.top), limits.top + limits.height - rect.height);
      }
      this.handlers.change(gesture.key, { ...rect, left, top });
      return;
    }
    let left = rect.left;
    let top = rect.top;
    let right = rect.left + rect.width;
    let bottom = rect.top + rect.height;
    if (gesture.edge.includes('w')) left += dx;
    if (gesture.edge.includes('e')) right += dx;
    if (gesture.edge.includes('n')) top += dy;
    if (gesture.edge.includes('s')) bottom += dy;
    this.handlers.change(gesture.key, normalize(left, top, right, bottom));
  }

  onPointerUp(event) {
    if (this.gesture?.id === event.pointerId) {
      const { key } = this.gesture;
      this.gesture = null;
      this.handlers.done(key);
    }
  }

  /** The rectangle a box stands for, as the page last drew it (whole, not just this tile's part). */
  rectOf(key) {
    return this.handlers.rectOf?.(key) ?? null;
  }

  dispose() {
    this.resizeObserver.disconnect();
    this.overlay.remove();
  }
}

/** The rectangle between two corners, in whole pixels. */
function normalize(x1, y1, x2, y2) {
  const left = Math.round(Math.min(x1, x2));
  const top = Math.round(Math.min(y1, y2));
  return { left, top, width: Math.round(Math.max(x1, x2)) - left, height: Math.round(Math.max(y1, y2)) - top };
}

function button(text, className, title, onClick) {
  const element = document.createElement('button');
  element.type = 'button';
  element.className = className;
  element.title = title;
  element.textContent = text;
  element.addEventListener('click', (event) => {
    event.stopPropagation();
    onClick();
  });
  // A press on a button is not the start of a drag.
  element.addEventListener('pointerdown', (event) => event.stopPropagation());
  return element;
}

const BIN_ICON = '<svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true"><path fill="currentColor" d="M6 1h4l1 1h3v2H2V2h3l1-1zm-3 4h10l-.8 9.2A1 1 0 0 1 11.2 15H4.8a1 1 0 0 1-1-.8L3 5zm3 2v6h1V7H6zm3 0v6h1V7H9z"/></svg>';

/**
 * Where the pointer is on the desktop, given every tile's layer: over the tile it is over, or, in
 * between or outside them, at the nearest point of the nearest tile. Screens side by side on the
 * desktop meet there, so a box dragged from one tile to the next follows the pointer across.
 * Null if no layer has a picture yet.
 */
export function pointOnDesktop(layers, event) {
  let nearest = null;
  for (const layer of layers) {
    const visible = layer.visibleBounds();
    if (!visible) {
      continue;
    }
    const dx = Math.max(visible.left - event.clientX, 0, event.clientX - visible.right);
    const dy = Math.max(visible.top - event.clientY, 0, event.clientY - visible.bottom);
    const distance = Math.hypot(dx, dy);
    if (!nearest || distance < nearest.distance) {
      nearest = { layer, visible, distance };
    }
  }
  return nearest ? nearest.layer.desktopPoint(event.clientX, event.clientY, nearest.visible) : null;
}
