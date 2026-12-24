namespace Migrator.Target.Core.Translation;

/// <summary>`src/lib/http.ts` of an app generated with `--api`: typed access to the table endpoints (`/api/data/&lt;table&gt;`) of the generated dotnet-api through fetch.</summary>
public static class HttpClientRuntime
{
    public const string Source = """
            // Table access of the generated .NET API (GET/POST/PUT/DELETE /api/data/<table>) through fetch. Base URL: window.__API_BASE__ or http://localhost:5000.
            const base = (): string => ((globalThis as { __API_BASE__?: string }).__API_BASE__ ?? 'http://localhost:5000').replace(/\/+$/, '');

            async function request<T>(url: string, method = 'GET', body?: unknown): Promise<T> {
              const response = await fetch(url, { method, headers: body === undefined ? undefined : { 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body) });
              if (!response.ok) {
                let detail = `${response.status} ${response.statusText}`;
                try { const problem = (await response.json()) as { error?: string; detail?: string }; detail = problem.error ?? problem.detail ?? detail; } catch { /* no body */ }
                throw new Error(detail);
              }
              return response.status === 204 ? (undefined as T) : ((await response.json()) as T);
            }

            /**
             * The REST resource of one table. `columns` maps the database column names to the DTO properties, so `rows()` can give the rows keyed by column
             * name like the DataTable of the original code (grids bind to those names).
             */
            export function resource<T extends object>(table: string, columns: Record<string, keyof T & string> = {}) {
              const url = (path = ''): string => `${base()}/api/data/${encodeURIComponent(table)}${path}`;
              const list = (): Promise<T[]> => request<T[]>(url());
              return {
                list,
                get: (id: number | string): Promise<T> => request<T>(url(`/${encodeURIComponent(String(id))}`)),
                find: (column: string, value: string | number): Promise<T[]> => request<T[]>(url(`?column=${encodeURIComponent(column)}&value=${encodeURIComponent(String(value))}`)),
                create: (entity: T): Promise<T> => request<T>(url(), 'POST', entity),
                update: (id: number | string, entity: T): Promise<T> => request<T>(url(`/${encodeURIComponent(String(id))}`), 'PUT', entity),
                remove: (id: number | string): Promise<void> => request<void>(url(`/${encodeURIComponent(String(id))}`), 'DELETE'),
                removeWhere: (column: string, value: string | number): Promise<{ deleted: number }> => request<{ deleted: number }>(url(`?column=${encodeURIComponent(column)}&value=${encodeURIComponent(String(value))}`), 'DELETE'),
                nextId: async (): Promise<number> => (await request<{ nextId: number }>(url('/next-id'))).nextId,
                /** Every row keyed by database column name. */
                rows: async (): Promise<Record<string, unknown>[]> =>
                  (await list()).map((dto) => Object.fromEntries(Object.entries(columns).map(([column, prop]) => [column, (dto as Record<string, unknown>)[prop]]))),
              };
            }
            """;
}
