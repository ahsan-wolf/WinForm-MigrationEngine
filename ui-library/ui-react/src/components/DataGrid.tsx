import { useRef, useState, type KeyboardEvent as ReactKeyboardEvent, type MouseEvent as ReactMouseEvent } from 'react';
import type { GridRow, WfGridCellEdit, WfGridCellEvent, WfGridColumn } from '@wfm/ui-core';

export interface WfDataGridProps {
  rows: GridRow[];
  columns: WfGridColumn[];
  selectionMode?: 'none' | 'single' | 'multi';
  sortable?: boolean;
  /**
   * `true`: no cell can be edited. `false` (like a WinForms DataGridView with ReadOnly = false): every column is editable except those with `editable: false`.
   * Left out: only columns with `editable: true` can be edited.
   */
  readOnly?: boolean;
  /** Field that identifies a row. Selection follows the key when rows are reloaded; without it rows are identified by object identity. */
  rowKey?: string;
  /** Rows per page; omit or 0 to show every row. */
  pageSize?: number;
  rowVisibility?: boolean[];
  selectedRowIndex?: number;
  selectedColumnIndex?: number;
  selectedRows?: GridRow[];
  /** Column widths can be dragged (default true). */
  resizable?: boolean;
  onRowSelect?: (rows: GridRow[]) => void;
  onCellSelectionChange?: (e: WfGridCellEvent) => void;
  onCellBeginEdit?: (e: WfGridCellEvent) => void;
  onCellClick?: (e: WfGridCellEvent) => void;
  onCellDoubleClick?: (e: WfGridCellEvent) => void;
  /** Called for every cell shown, before it is drawn; the handler may replace `e.value` (CellFormatting). Keep it free of side effects: it runs on every render. */
  onCellFormatting?: (e: WfGridCellEvent) => void;
  /** An edited cell: the grid never changes `rows`; the parent applies the value. Without this callback the edit is kept inside the grid. */
  onCellEdit?: (e: WfGridCellEdit) => void;
  id?: string;
  className?: string;
}

function formatCell(value: unknown, format: string | undefined): string {
  if (value === null || value === undefined) return '';
  if (format === 'd' || format === 'date') {
    const d = new Date(String(value));
    return Number.isNaN(d.getTime()) ? String(value) : d.toLocaleDateString();
  }
  if (format === 'number' && typeof value === 'number') return value.toLocaleString();
  return String(value);
}

const compare = (x: unknown, y: unknown): number =>
  x === y ? 0 : typeof x === 'number' && typeof y === 'number' ? x - y : String(x ?? '') < String(y ?? '') ? -1 : 1;

export function WfDataGrid({
  rows, columns, selectionMode = 'single', sortable = true, readOnly, rowKey, pageSize, rowVisibility, selectedRowIndex, selectedColumnIndex, selectedRows,
  resizable = true, onRowSelect, onCellSelectionChange, onCellBeginEdit, onCellClick, onCellDoubleClick, onCellFormatting, onCellEdit, id, className,
}: WfDataGridProps) {
  const keyOf = (row: GridRow): unknown => (rowKey ? row[rowKey] : row);
  const [selectedState, setSelectedState] = useState<ReadonlySet<unknown>>(new Set());
  const [sort, setSort] = useState<{ field: string; dir: 1 | -1 } | null>(null);
  const [page, setPage] = useState(0);
  const [widths, setWidths] = useState<Record<number, number>>({});
  const [editing, setEditing] = useState<{ key: unknown; col: number; draft: string } | null>(null);
  const [overrides, setOverrides] = useState<ReadonlyMap<unknown, Record<string, unknown>>>(new Map());
  const [activeField, setActiveField] = useState<string | null>(null);
  const [lastKey, setLastKey] = useState<unknown>(undefined);
  const [activeCellState, setActiveCellState] = useState({ row: -1, column: -1 });
  const activeCell = {
    row: selectedRowIndex ?? activeCellState.row,
    column: selectedColumnIndex ?? activeCellState.column,
  };
  // The cell being edited, readable from event handlers that run after it was closed (a removed input may still fire blur).
  const activeEdit = useRef<{ key: unknown; col: number } | null>(null);

  const selected: ReadonlySet<unknown> = selectedRows !== undefined
    ? new Set(selectedRows.map(row => rowKey ? row[rowKey] : row))
    : selectedRowIndex !== undefined
      ? new Set(rows[selectedRowIndex] ? [rowKey ? rows[selectedRowIndex][rowKey] : rows[selectedRowIndex]] : [])
      : selectedState;

  // Recomputed each render because the page model mutates rows in place.
  const order = rows.map((_, i) => i).filter(i => rowVisibility?.[i] !== false);
  if (sort) order.sort((a, b) => compare(rows[a][sort.field], rows[b][sort.field]) * sort.dir);
  const paged = !!pageSize && pageSize > 0;
  const pageCount = paged ? Math.max(1, Math.ceil(order.length / pageSize)) : 1;
  const current = Math.min(page, pageCount - 1);
  const visible = paged ? order.slice(current * pageSize, (current + 1) * pageSize) : order;
  const visibleColumns = columns.map((column, index) => ({ column, index })).filter(entry => entry.column.visible !== false);

  const emitSelection = (keys: ReadonlySet<unknown>) => onRowSelect?.(rows.filter(r => keys.has(keyOf(r))));
  const emitCellSelection = (rowIndex: number, columnIndex: number) => {
    const row = rows[rowIndex];
    const column = columns[columnIndex];
    if (!row) return;
    onCellSelectionChange?.({
      row, field: column?.field ?? '', rowIndex, columnIndex,
      ...(column ? { value: cellValue(row, column.field) } : {}),
    });
  };
  const setActive = (row: number, column: number, notify: boolean) => {
    const next = { row, column };
    const changed = activeCell.row !== row || activeCell.column !== column;
    setActiveCellState(next);
    if (notify && changed) emitCellSelection(row, column);
  };
  const pick = (rowIndex: number, additive: boolean) => {
    if (selectionMode === 'none') return;
    const key = keyOf(rows[rowIndex]);
    const next = new Set(selectionMode === 'multi' && additive ? selected : []);
    if (next.has(key)) next.delete(key); else next.add(key);
    setSelectedState(next);
    setLastKey(key);
    emitSelection(next);
    setActive(rowIndex, activeCell.column, true);
  };

  const cellValue = (row: GridRow, field: string): unknown => overrides.get(keyOf(row))?.[field] ?? row[field];
  const canEdit = (c: WfGridColumn) => !readOnly && (c.editable ?? readOnly === false);

  const apply = (row: GridRow, rowIndex: number, ci: number, c: WfGridColumn, value: unknown) => {
    if (onCellEdit) onCellEdit({ row, field: c.field, rowIndex, columnIndex: ci, value });
    else setOverrides(prev => new Map(prev).set(keyOf(row), { ...prev.get(keyOf(row)), [c.field]: value }));
  };
  /** Ends the open editor and applies its value, once: Enter and the blur that follows it must not both commit. */
  const commit = (row: GridRow, rowIndex: number, ci: number, value: unknown) => {
    const open = activeEdit.current;
    if (!open || open.key !== keyOf(row) || open.col !== ci) return;
    activeEdit.current = null;
    setEditing(null);
    const column = columns[ci];
    if (column) apply(row, rowIndex, ci, column, value);
  };
  const cancel = () => { activeEdit.current = null; setEditing(null); };
  const parse = (c: WfGridColumn, draft: string, old: unknown): unknown =>
    c.format === 'number' || typeof old === 'number' ? (draft.trim() !== '' && !Number.isNaN(Number(draft)) ? Number(draft) : old) : draft;
  const canBeginCellEdit = (row: GridRow, rowIndex: number, c: WfGridColumn, ci: number): boolean => {
    if (!canEdit(c)) return false;
    const event: WfGridCellEvent = { row, field: c.field, rowIndex, columnIndex: ci, value: cellValue(row, c.field) };
    onCellBeginEdit?.(event);
    return !event.cancel;
  };
  const beginEdit = (row: GridRow, c: WfGridColumn, ci: number) => {
    const rowIndex = rows.indexOf(row);
    if (!canBeginCellEdit(row, rowIndex, c, ci) || typeof cellValue(row, c.field) === 'boolean') return;
    activeEdit.current = { key: keyOf(row), col: ci };
    setEditing({ key: keyOf(row), col: ci, draft: String(cellValue(row, c.field) ?? '') });
  };

  const startResize = (ci: number, e: ReactMouseEvent<HTMLElement>) => {
    e.preventDefault(); e.stopPropagation();
    const th = (e.currentTarget as HTMLElement).parentElement!;
    const startX = e.clientX; const startW = widths[ci] ?? th.getBoundingClientRect().width ?? 80;
    const move = (m: MouseEvent) => setWidths(w => ({ ...w, [ci]: Math.max(30, startW + m.clientX - startX) }));
    const up = () => { document.removeEventListener('mousemove', move); document.removeEventListener('mouseup', up); };
    document.addEventListener('mousemove', move); document.addEventListener('mouseup', up);
  };

  const onKeyDown = (e: ReactKeyboardEvent<HTMLDivElement>) => {
    if ((e.target as HTMLElement).tagName === 'INPUT') return;
    const at = visible.findIndex(i => keyOf(rows[i]) === lastKey);
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      const next = visible[Math.min(Math.max(at + (e.key === 'ArrowDown' ? 1 : -1), 0), visible.length - 1)];
      if (next !== undefined) { pick(next, false); e.preventDefault(); }
    } else if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
      const currentRow = visible.includes(activeCell.row) ? activeCell.row : visible[0];
      const currentColumn = visibleColumns.findIndex(entry => entry.index === activeCell.column);
      const nextColumn = visibleColumns[Math.min(Math.max(currentColumn + (e.key === 'ArrowRight' ? 1 : -1), 0), visibleColumns.length - 1)];
      if (currentRow !== undefined && nextColumn) {
        setActiveField(nextColumn.column.field);
        setActive(currentRow, nextColumn.index, true);
        e.preventDefault();
      }
    } else if ((e.key === 'F2' || e.key === 'Enter') && at >= 0) {
      const currentField = selectedColumnIndex !== undefined ? columns[selectedColumnIndex]?.field ?? null : activeField;
      const ci = columns.findIndex(x => x.field === currentField && canEdit(x));
      const target = ci >= 0 ? ci : columns.findIndex(canEdit);
      if (target >= 0) { beginEdit(rows[visible[at]], columns[target], target); e.preventDefault(); }
    }
  };

  return (
    <div id={id} className={`wf-datagrid${className ? ' ' + className : ''}`} tabIndex={0} onKeyDown={onKeyDown}>
      <table role="grid" aria-multiselectable={selectionMode === 'multi'}>
        <thead>
          <tr>
            {visibleColumns.map(({ column: c, index: ci }) => {
              const width = widths[ci] ?? c.width;
              return (
                <th key={`${ci}:${c.field}`} style={width ? { width, minWidth: width } : undefined} scope="col"
                    aria-sort={sort?.field === c.field ? (sort.dir === 1 ? 'ascending' : 'descending') : undefined}
                    onClick={sortable ? () => setSort(s => ({ field: c.field, dir: s?.field === c.field && s.dir === 1 ? -1 : 1 })) : undefined}>
                  {c.header}{sort?.field === c.field ? (sort.dir === 1 ? ' ▲' : ' ▼') : ''}
                  {resizable && <span className="wf-grid-resizer" role="separator" aria-orientation="vertical" onMouseDown={e => startResize(ci, e)} onClick={e => e.stopPropagation()} />}
                </th>
              );
            })}
          </tr>
        </thead>
        <tbody>
          {visible.map(i => {
            const row = rows[i];
            const isSelected = selected.has(keyOf(row));
            return (
              <tr key={rowKey ? String(row[rowKey]) : i} aria-selected={isSelected} className={isSelected ? 'wf-row-selected' : undefined} onClick={e => pick(i, e.ctrlKey || e.metaKey)}>
                {visibleColumns.map(({ column: c, index: ci }) => {
                  const value = cellValue(row, c.field);
                  let shown = value;
                  if (onCellFormatting) {
                    const formatting: WfGridCellEvent = { row, field: c.field, rowIndex: i, columnIndex: ci, value };
                    onCellFormatting(formatting);
                    shown = formatting.value;
                  }
                  const isEditing = editing !== null && editing.key === keyOf(row) && editing.col === ci;
                  return (
                    <td key={`${ci}:${c.field}`} aria-selected={activeCell.row === i && activeCell.column === ci}
                        onClick={e => {
                          e.stopPropagation();
                          setActiveField(c.field);
                          setActive(i, ci, true);
                          onCellClick?.({ row, field: c.field, rowIndex: i, columnIndex: ci, value });
                          pick(i, e.ctrlKey || e.metaKey);
                        }}
                        onDoubleClick={() => { onCellDoubleClick?.({ row, field: c.field, rowIndex: i, columnIndex: ci, value }); beginEdit(row, c, ci); }}>
                      {isEditing ? (
                        <input className="wf-grid-edit" autoFocus value={editing.draft} onChange={e => setEditing({ ...editing, draft: e.target.value })}
                               onClick={e => e.stopPropagation()}
                               onKeyDown={e => { if (e.key === 'Enter') commit(row, i, ci, parse(c, editing.draft, value)); else if (e.key === 'Escape') cancel(); e.stopPropagation(); }}
                               onBlur={() => commit(row, i, ci, parse(c, editing.draft, value))} />
                      ) : typeof value === 'boolean' && canEdit(c) ? (
                        <input type="checkbox" checked={value} onClick={e => e.stopPropagation()} onChange={e => { if (canBeginCellEdit(row, i, c, ci)) apply(row, i, ci, c, e.target.checked); }} aria-label={c.header} />
                      ) : (c.formatter ? c.formatter(shown, row) : formatCell(shown, c.format))}
                    </td>
                  );
                })}
              </tr>
            );
          })}
          {visible.length === 0 && <tr><td className="wf-grid-empty" colSpan={Math.max(visibleColumns.length, 1)}>No rows</td></tr>}
        </tbody>
      </table>
      {paged && pageCount > 1 && (
        <div className="wf-grid-pager" role="navigation" aria-label="Pages">
          <button type="button" aria-label="Previous page" disabled={current === 0} onClick={() => setPage(current - 1)}>‹</button>
          <span aria-live="polite">Page {current + 1} of {pageCount}</span>
          <button type="button" aria-label="Next page" disabled={current >= pageCount - 1} onClick={() => setPage(current + 1)}>›</button>
        </div>
      )}
    </div>
  );
}
