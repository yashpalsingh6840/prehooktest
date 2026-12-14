import {
  Children,
  Fragment,
  isValidElement,
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type ChangeEvent,
  type KeyboardEvent,
  type ReactElement,
  type ReactNode,
} from "react";
import { createPortal } from "react-dom";

/** The search box is shown when there are more options than this. 0 = every dropdown has one. */
const SEARCH_THRESHOLD = 0;

type Opt = { value: string; label: string; disabled: boolean };

function textOf(node: ReactNode): string {
  if (node === null || node === undefined || typeof node === "boolean") return "";
  if (typeof node === "string" || typeof node === "number") return String(node);
  if (Array.isArray(node)) return node.map(textOf).join("");
  if (isValidElement(node)) return textOf((node.props as { children?: ReactNode }).children);
  return "";
}

/** Reads <option> children the same way a native <select> does, looking through fragments and arrays. */
function collectOptions(children: ReactNode, out: Opt[] = []): Opt[] {
  Children.forEach(children, (child) => {
    if (!isValidElement(child)) return;
    const el = child as ReactElement<{ value?: string | number; disabled?: boolean; children?: ReactNode }>;
    if (el.type === Fragment) {
      collectOptions(el.props.children, out);
    } else if (el.type === "option") {
      const label = textOf(el.props.children);
      out.push({
        value: el.props.value !== undefined ? String(el.props.value) : label,
        label,
        disabled: !!el.props.disabled,
      });
    }
  });
  return out;
}

type Props = {
  value: string | number | undefined;
  onChange?: (e: ChangeEvent<HTMLSelectElement>) => void;
  children?: ReactNode;
  className?: string;
  id?: string;
  disabled?: boolean;
  title?: string;
  name?: string;
  "aria-label"?: string;
};

/**
 * Drop-in replacement for a native <select>: same props (value, onChange with e.target.value, <option> children,
 * className), but the list can be searched by typing. Every dropdown shows a search box
 * (SEARCH_THRESHOLD = 0). Keyboard: arrows, Enter, Escape; typing a letter
 * while the button is focused opens the list and starts the search.
 */
export default function Select({ value, onChange, children, className, id, disabled, title, name, ...rest }: Props) {
  const options = useMemo(() => collectOptions(children), [children]);
  const current = String(value ?? "");
  const selected = options.find((o) => o.value === current);
  const [open, setOpen] = useState(false);
  const [query, setQuery] = useState("");
  const [active, setActive] = useState(0);
  const [pos, setPos] = useState({ top: 0, left: 0, minWidth: 0 });
  const btnRef = useRef<HTMLButtonElement>(null);
  const popRef = useRef<HTMLDivElement>(null);
  const searchRef = useRef<HTMLInputElement>(null);
  const showSearch = options.length > SEARCH_THRESHOLD;

  const filtered = useMemo(() => {
    const q = query.trim().toLowerCase();
    return q ? options.filter((o) => o.label.toLowerCase().includes(q)) : options;
  }, [options, query]);

  const close = useCallback(() => {
    setOpen(false);
    setQuery("");
  }, []);

  const openList = useCallback((initialQuery = "") => {
    if (disabled) return;
    const r = btnRef.current?.getBoundingClientRect();
    if (r) setPos({ top: r.bottom + 4, left: r.left, minWidth: r.width });
    setQuery(initialQuery);
    setActive(0);
    setOpen(true);
  }, [disabled]);

  const choose = useCallback(
    (o: Opt) => {
      if (o.disabled) return;
      close();
      if (o.value !== current) {
        onChange?.({ target: { value: o.value, name }, currentTarget: { value: o.value, name } } as unknown as ChangeEvent<HTMLSelectElement>);
      }
      btnRef.current?.focus();
    },
    [close, current, name, onChange],
  );

  // Close on outside click, resize, or scrolling anything other than the list itself.
  useEffect(() => {
    if (!open) return;
    const down = (e: MouseEvent) => {
      const t = e.target as Node;
      if (!popRef.current?.contains(t) && !btnRef.current?.contains(t)) close();
    };
    const scroll = (e: Event) => {
      if (!popRef.current?.contains(e.target as Node)) close();
    };
    document.addEventListener("mousedown", down);
    window.addEventListener("scroll", scroll, true);
    window.addEventListener("resize", close);
    return () => {
      document.removeEventListener("mousedown", down);
      window.removeEventListener("scroll", scroll, true);
      window.removeEventListener("resize", close);
    };
  }, [open, close]);

  useEffect(() => {
    if (open && showSearch) searchRef.current?.focus();
  }, [open, showSearch]);

  useEffect(() => setActive(0), [query]);

  // Keep the highlighted row in view.
  useEffect(() => {
    if (!open) return;
    popRef.current?.querySelector<HTMLElement>(`[data-i="${active}"]`)?.scrollIntoView({ block: "nearest" });
  }, [active, open]);

  const onListKey = (e: KeyboardEvent) => {
    if (e.key === "ArrowDown") {
      e.preventDefault();
      setActive((a) => Math.min(a + 1, filtered.length - 1));
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      setActive((a) => Math.max(a - 1, 0));
    } else if (e.key === "Enter") {
      e.preventDefault();
      const o = filtered[active];
      if (o) choose(o);
    } else if (e.key === "Escape") {
      e.preventDefault();
      close();
      btnRef.current?.focus();
    } else if (e.key === "Tab") {
      close();
    }
  };

  const onButtonKey = (e: KeyboardEvent) => {
    if (open) return;
    if (e.key === "ArrowDown" || e.key === "ArrowUp" || e.key === "Enter" || e.key === " ") {
      e.preventDefault();
      openList();
    } else if (e.key.length === 1 && !e.ctrlKey && !e.metaKey && !e.altKey) {
      e.preventDefault();
      openList(showSearch ? e.key : "");
    }
  };

  // The button is as wide as the longest option, like a native select, so the layout does not jump on change.
  const widest = options.reduce((a, o) => (o.label.length > a.length ? o.label : a), "");

  return (
    <>
      <button
        type="button"
        ref={btnRef}
        id={id}
        title={title}
        aria-label={rest["aria-label"]}
        aria-haspopup="listbox"
        aria-expanded={open}
        disabled={disabled}
        onClick={(e) => {
          e.stopPropagation();
          open ? close() : openList();
        }}
        onKeyDown={onButtonKey}
        className={`${className ?? ""} inline-flex cursor-pointer items-center justify-between gap-2 text-left disabled:cursor-not-allowed disabled:opacity-60`}
      >
        <span className="grid min-w-0 flex-1">
          <span className="invisible col-start-1 row-start-1 h-0 overflow-hidden whitespace-nowrap">{widest}</span>
          <span className="col-start-1 row-start-1 truncate">{selected?.label ?? ""}</span>
        </span>
        <span aria-hidden className="shrink-0 text-[10px] text-gray-500">
          &#9662;
        </span>
      </button>
      {open &&
        createPortal(
          <div
            ref={popRef}
            role="listbox"
            onKeyDown={onListKey}
            style={{ position: "fixed", top: pos.top, left: pos.left, minWidth: pos.minWidth, zIndex: 1000 }}
            className="max-w-[min(32rem,90vw)] overflow-hidden rounded border border-gray-300 bg-white text-sm text-gray-900 shadow-lg"
          >
            {showSearch && (
              <input
                ref={searchRef}
                value={query}
                onChange={(e) => setQuery(e.target.value)}
                placeholder="Type to search..."
                className="w-full border-b border-gray-200 px-2 py-1.5 text-sm outline-none"
              />
            )}
            <div className="max-h-64 overflow-y-auto py-1">
              {filtered.length === 0 && <div className="px-3 py-1.5 text-gray-500">No matches</div>}
              {filtered.map((o, i) => (
                <div
                  key={`${o.value}-${i}`}
                  data-i={i}
                  role="option"
                  aria-selected={o.value === current}
                  aria-disabled={o.disabled}
                  onMouseEnter={() => setActive(i)}
                  onMouseDown={(e) => e.preventDefault()}
                  onClick={() => choose(o)}
                  className={`cursor-pointer whitespace-nowrap px-3 py-1 ${i === active ? "bg-blue-50" : ""} ${
                    o.value === current ? "font-semibold" : ""
                  } ${o.disabled ? "cursor-not-allowed text-gray-400" : ""}`}
                >
                  {o.label || " "}
                </div>
              ))}
            </div>
          </div>,
          document.body,
        )}
    </>
  );
}
