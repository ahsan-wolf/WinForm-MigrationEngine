import { useState } from 'react';
import { createRoot } from 'react-dom/client';
import { WfButton, WfDataGrid, WfTextBox, type GridRow, type WfGridColumn } from '../../../src';

type Order = GridRow & { id: string; name: string; amount: number; active: boolean };

const columns: WfGridColumn[] = [
  { field: 'name', header: 'Name', editable: true },
  { field: 'amount', header: 'Amount', format: 'number' },
  { field: 'active', header: 'Active', editable: true },
];

function App() {
  const [name, setName] = useState('');
  const [savedName, setSavedName] = useState('Not saved');
  const [rows, setRows] = useState<Order[]>([
    { id: 'a', name: 'Alpha', amount: 10, active: true },
    { id: 'b', name: 'Beta', amount: 20, active: false },
    { id: 'c', name: 'Gamma', amount: 30, active: true },
  ]);
  const [selected, setSelected] = useState('Selected: none');
  const [cell, setCell] = useState('Cell: none');

  return (
    <main>
      <h1>React UI browser test fixture</h1>
      <label htmlFor="customer-name">Customer name</label>
      <WfTextBox id="customer-name" value={name} onValueChange={setName} />
      <WfButton id="save-name" text="Save" onClick={() => setSavedName(`Saved: ${name}`)} />
      <output aria-label="Save status">{savedName}</output>

      <h2>Orders</h2>
      <output aria-label="Selection status">{selected}</output>
      <output aria-label="Cell status">{cell}</output>
      <WfDataGrid
        id="orders-grid"
        rows={rows}
        columns={columns}
        rowKey="id"
        pageSize={2}
        onRowSelect={selection => setSelected(`Selected: ${selection.map(row => String(row.name)).join(', ') || 'none'}`)}
        onCellClick={event => setCell(`Cell: ${String(event.row.name)} / ${event.field}`)}
        onCellEdit={event => {
          setRows(current => current.map((row, index) =>
            index === event.rowIndex ? { ...row, [event.field]: event.value } : row));
        }}
      />
    </main>
  );
}

createRoot(document.getElementById('root')!).render(<App />);
