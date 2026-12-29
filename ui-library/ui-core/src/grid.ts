export interface WfGridColumn {
  field: string; header: string; width?: number; format?: 'date' | 'number' | string;
  visible?: boolean;
  /** Cells of this column can be edited in place (double-click, or F2 / Enter on the selected row). `false` keeps it read-only even when the grid has `readOnly={false}`. */
  editable?: boolean;
  /** Custom cell text (the counterpart of WinForms `CellFormatting`): receives the cell value and its row. */
  formatter?: (value: unknown, row: GridRow) => string;
}
export type GridRow = Record<string, unknown>;
export interface WfGridCellEdit extends WfGridCellEvent { value: unknown }
/** A click or double click on a cell: the counterpart of DataGridViewCellEventArgs (`RowIndex`, `ColumnIndex`). */
export interface WfGridCellEvent {
  row: GridRow; field: string; rowIndex: number; columnIndex: number;
  /** Only in `onCellFormatting`: the cell's value, which the handler may replace (DataGridViewCellFormattingEventArgs.Value). */
  value?: unknown;
  /** A before-edit handler can set this to prevent opening the editor. */
  cancel?: boolean;
}

/**
 * The page model of a data grid, as generated pages keep it: the columns, the rows (one object per row, keyed by column field) and the selected rows.
 * The helpers below are the counterparts of the DataGridView members WinForms code uses (`Rows.Add`, `Rows[i].Cells[k].Value`, `Columns.Add`, ...), so translated
 * code reads like the original. Columns may be created at run time, so a column index is always resolved through `columns` (never a fixed field).
 */
export interface WfGridModel {
  columns: WfGridColumn[];
  rows: GridRow[];
  selected: GridRow[];
  selectedRowIndex?: number;
  selectedColumnIndex?: number;
  rowVisibility?: boolean[];
}

/** `Columns.Add(name, headerText)`: returns the new column's index (`Columns.Count` before the call). */
export function wfGridAddColumn(grid: WfGridModel, name: string, header?: string, width?: number): number {
  grid.columns.push({ field: name, header: header ?? name, ...(width !== undefined ? { width } : {}) });
  return grid.columns.length - 1;
}

/** The column a cell key names: a column index, or the column's field, name or header text. */
function column(grid: WfGridModel, key: number | string): WfGridColumn | undefined {
  if (typeof key === 'number') return grid.columns[key];
  return grid.columns.find(c => c.field === key) ?? grid.columns.find(c => c.header === key);
}

/** `Rows.Add(v0, v1, ...)`: one value per column in order (extra values get generated columns); returns the new row's index. */
export function wfGridAddRow(grid: WfGridModel, values: unknown[] = []): number {
  while (grid.columns.length < values.length) wfGridAddColumn(grid, `column${grid.columns.length + 1}`);
  const row: GridRow = {};
  grid.columns.forEach((c, i) => { row[c.field] = values[i] ?? null; });
  grid.rows.push(row);
  (grid.rowVisibility ??= []).push(true);
  return grid.rows.length - 1;
}

/** `Rows.Insert(i, ...)`: inserts a visible row and keeps row-visibility state aligned. */
export function wfGridInsertRow(grid: WfGridModel, index: number, values: unknown[] = []): number {
  if (!Number.isInteger(index) || index < 0 || index > grid.rows.length)
    throw new RangeError(`Grid row index ${index} is outside the insertion range.`);
  const at = index;
  while (grid.columns.length < values.length) wfGridAddColumn(grid, `column${grid.columns.length + 1}`);
  const row: GridRow = {};
  grid.columns.forEach((c, i) => { row[c.field] = values[i] ?? null; });
  grid.rows.splice(at, 0, row);
  (grid.rowVisibility ??= []).splice(at, 0, true);
  return at;
}

/** `Rows.Clear()` also forgets the selection. */
export function wfGridClearRows(grid: WfGridModel): void {
  grid.rows.splice(0);
  grid.selected = [];
  grid.rowVisibility?.splice(0);
  grid.selectedRowIndex = -1;
}

/** `Rows.Remove(row)` / `Rows.RemoveAt(i)` by row object. */
export function wfGridRemoveRow(grid: WfGridModel, row: GridRow): void {
  const at = grid.rows.indexOf(row);
  if (at < 0) throw new RangeError('Grid row is not in the row collection.');
  grid.rows.splice(at, 1);
  grid.rowVisibility?.splice(at, 1);
  if (grid.selectedRowIndex === at) grid.selectedRowIndex = -1;
  else if (grid.selectedRowIndex !== undefined && grid.selectedRowIndex > at) grid.selectedRowIndex--;
  grid.selected = grid.selected.filter(picked => picked !== row);
}

export function wfGridRemoveRowAt(grid: WfGridModel, index: number): void {
  const row = grid.rows[index];
  if (!row) throw new RangeError(`Grid row index ${index} is outside the row collection.`);
  wfGridRemoveRow(grid, row);
}

/** `Columns.RemoveAt(i)` / `Columns.Remove(column)`. */
export function wfGridRemoveColumn(grid: WfGridModel, key: number | string): void {
  const at = typeof key === 'number' ? key : grid.columns.findIndex(c => c.field === key || c.header === key);
  if (!Number.isInteger(at) || at < 0 || at >= grid.columns.length)
    throw new RangeError(`Grid column '${key}' is outside the column collection.`);
  const [removed] = grid.columns.splice(at, 1);
  if (removed) for (const row of grid.rows) delete row[removed.field];
  if (grid.selectedColumnIndex === at) grid.selectedColumnIndex = -1;
  else if (grid.selectedColumnIndex !== undefined && grid.selectedColumnIndex > at) grid.selectedColumnIndex--;
}

export function wfGridSetSelectedRow(grid: WfGridModel, rowIndex: number): void {
  if (!Number.isInteger(rowIndex) || rowIndex < -1 || rowIndex >= grid.rows.length)
    throw new RangeError(`Grid row index ${rowIndex} is outside the row collection.`);
  const row = rowIndex >= 0 ? grid.rows[rowIndex] : undefined;
  grid.selectedRowIndex = row ? rowIndex : -1;
  grid.selected = row ? [row] : [];
}

export function wfGridSetRowSelected(grid: WfGridModel, row: GridRow, selected: boolean): void {
  const rowIndex = grid.rows.indexOf(row);
  if (rowIndex < 0) throw new RangeError('Grid selection row is not in the row collection.');
  const at = grid.selected.indexOf(row);
  if (selected && at < 0) grid.selected = [...grid.selected, row];
  else if (!selected && at >= 0) grid.selected = grid.selected.filter(item => item !== row);
  if (selected) grid.selectedRowIndex = rowIndex;
  else if (grid.selectedRowIndex === rowIndex)
    grid.selectedRowIndex = grid.selected.length > 0 ? grid.rows.indexOf(grid.selected[grid.selected.length - 1]) : -1;
}

/** `row.Cells[key].Value` */
export function wfGridCell(grid: WfGridModel, row: GridRow | number | undefined, key: number | string): unknown {
  const c = column(grid, key);
  const record = typeof row === 'number' ? grid.rows[row] : row;
  if (!record) throw new RangeError('Grid row is outside the row collection.');
  if (!c) throw new RangeError(`Grid column '${key}' is outside the column collection.`);
  return record[c.field];
}

/** `row.Cells[key].Value = value` */
export function wfGridSetCell(grid: WfGridModel, row: GridRow | number | undefined, key: number | string, value: unknown): void {
  const c = column(grid, key);
  const record = typeof row === 'number' ? grid.rows[row] : row;
  if (!record) throw new RangeError('Grid row is outside the row collection.');
  if (!c) throw new RangeError(`Grid column '${key}' is outside the column collection.`);
  record[c.field] = value;
}

/** Generic grid indexer: `grid[rowIndex, columnIndexOrName]`. */
export function wfGridCellAt(grid: WfGridModel, rowIndex: number, key: number | string): unknown {
  return wfGridCell(grid, rowIndex, key);
}

/** Generic grid indexer setter: `grid[rowIndex, columnIndexOrName] = value`. */
export function wfGridSetCellAt(grid: WfGridModel, rowIndex: number, key: number | string, value: unknown): void {
  wfGridSetCell(grid, rowIndex, key, value);
}

export function wfGridRowVisible(grid: WfGridModel, rowIndex: number): boolean {
  if (!Number.isInteger(rowIndex) || rowIndex < 0 || rowIndex >= grid.rows.length)
    throw new RangeError(`Grid row index ${rowIndex} is outside the row collection.`);
  return grid.rowVisibility?.[rowIndex] !== false;
}

export function wfGridSetRowVisible(grid: WfGridModel, rowIndex: number, visible: boolean): void {
  if (!Number.isInteger(rowIndex) || rowIndex < 0 || rowIndex >= grid.rows.length)
    throw new RangeError(`Grid row index ${rowIndex} is outside the row collection.`);
  const rowVisibility = grid.rowVisibility ??= Array.from({ length: grid.rows.length }, () => true);
  rowVisibility[rowIndex] = visible;
}

export function wfGridColumnVisible(grid: WfGridModel, key: number | string): boolean {
  const target = column(grid, key);
  if (!target) throw new RangeError(`Grid column '${key}' is outside the column collection.`);
  return target.visible !== false;
}

export function wfGridSetColumnVisible(grid: WfGridModel, key: number | string, visible: boolean): void {
  const target = column(grid, key);
  if (!target) throw new RangeError(`Grid column '${key}' is outside the column collection.`);
  target.visible = visible;
}

/** Normalize plain record arrays, DataTable instances, and DataSet-like table collections to the generic grid row shape. */
export function wfGridRowsFromSource(source: unknown): GridRow[] {
  if (source == null) return [];
  if (Array.isArray(source)) return source.map(toGridRow);
  if (typeof source !== 'object') throw new TypeError('Grid data source must be an array, DataTable, or DataSet.');

  const record = source as Record<string, unknown>;
  if (typeof record.toObjects === 'function')
    return (record.toObjects as () => unknown[])().map(toGridRow);
  if (Array.isArray(record.rows)) return record.rows.map(toGridRow);

  const tables = record.tables;
  if (tables !== null && typeof tables === 'object') {
    const collection = tables as Record<string, unknown>;
    if (typeof collection.get === 'function')
      return wfGridRowsFromSource((collection.get as (index: number) => unknown)(0));
  }

  const defaultTable = record.Table;
  if (Array.isArray(defaultTable)) return defaultTable.map(toGridRow);
  const tableArrays = Object.values(record).filter(Array.isArray);
  if (tableArrays.length === 1) return tableArrays[0].map(toGridRow);
  if (tableArrays.length > 1)
    throw new TypeError('Grid data source contains multiple tables; select a table before binding it.');
  throw new TypeError('Grid data source did not expose a supported row collection.');
}

export function wfGridSetDataSource(grid: WfGridModel, source: unknown): void {
  grid.rows = wfGridRowsFromSource(source);
  grid.selected = [];
  grid.selectedRowIndex = -1;
  grid.selectedColumnIndex = -1;
  grid.rowVisibility = [];
}

/** DataRow indexer: numeric keys resolve using inferred schema order; strings resolve case-insensitively. */
export function wfDataRowCell(row: unknown, key: number | string, columns: readonly string[]): unknown {
  if (row == null || typeof row !== 'object') throw new TypeError('DataRow access requires a row object.');
  const record = row as Record<string, unknown>;
  const columnName = typeof key === 'number'
    ? columns[key]
    : columns.find(name => name.toLocaleLowerCase() === key.toLocaleLowerCase()) ?? key;
  if (columnName === undefined) throw new RangeError(`DataRow column index ${key} is outside the inferred schema.`);
  if (typeof record.item === 'function') return (record.item as (nameOrIndex: string | number) => unknown)(key);
  const actualName = Object.keys(record).find(name => name.toLocaleLowerCase() === columnName.toLocaleLowerCase());
  return actualName === undefined ? undefined : record[actualName];
}

export function wfDataRowSetCell(row: unknown, key: number | string, columns: readonly string[], value: unknown): void {
  if (row == null || typeof row !== 'object') throw new TypeError('DataRow access requires a row object.');
  const record = row as Record<string, unknown>;
  const columnName = typeof key === 'number'
    ? columns[key]
    : columns.find(name => name.toLocaleLowerCase() === key.toLocaleLowerCase()) ?? key;
  if (columnName === undefined) throw new RangeError(`DataRow column index ${key} is outside the inferred schema.`);
  if (typeof record.setItem === 'function') {
    (record.setItem as (nameOrIndex: string | number, next: unknown) => void)(key, value);
    return;
  }
  const actualName = Object.keys(record).find(name => name.toLocaleLowerCase() === columnName.toLocaleLowerCase()) ?? columnName;
  record[actualName] = value;
}

function toGridRow(value: unknown): GridRow {
  if (value !== null && typeof value === 'object') {
    const record = value as Record<string, unknown>;
    if (typeof record.toObject === 'function')
      return (record.toObject as () => GridRow)();
    return record;
  }
  throw new TypeError('Grid data source contains a value that is not a row object.');
}
