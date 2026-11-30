import { Dialog, DIALOG_DATA, DialogRef } from '@angular/cdk/dialog'
import { HttpClient, HttpErrorResponse } from '@angular/common/http'
import { ChangeDetectionStrategy, Component, DestroyRef, inject, Injectable, signal } from '@angular/core'
import { takeUntilDestroyed } from '@angular/core/rxjs-interop'
import { FormsModule } from '@angular/forms'
import { debounceTime, Subject, switchMap, takeWhile, timer } from 'rxjs'
import { ConnectionProfile } from '../core/protocol'
import { Session } from '../core/session'

export interface DumpDialogData {
  connection: ConnectionProfile
  /** One schema, or the whole database. */
  schema: string | null
}

type Format = 'plain' | 'custom'
type Content = 'all' | 'schema' | 'data'

interface ToolInfo {
  found: boolean
  path?: string
  version?: string
  error?: string
}

interface DumpStatus {
  id: string
  state: 'running' | 'done' | 'failed' | 'cancelled'
  path: string
  current: string | null
  tables: number
  bytes: number
  elapsedMs: number
  error: string | null
}

const FORMATS: { id: Format; label: string; hint: string }[] = [
  { id: 'plain', label: 'SQL script', hint: '.sql: readable, runs in any SQL client (psql -f)' },
  {
    id: 'custom',
    label: 'Archive',
    hint: '.dump: compressed, restore with pg_restore (pick objects, parallel)',
  },
]
const CONTENTS: { id: Content; label: string }[] = [
  { id: 'all', label: 'Structure and data' },
  { id: 'schema', label: 'Structure only' },
  { id: 'data', label: 'Data only' },
]

/** Opens the dump dialog from anywhere (sidebar, schema tree, palette). */
@Injectable({ providedIn: 'root' })
export class DumpLauncher {
  private readonly dialog = inject(Dialog)

  open(connection: ConnectionProfile, schema: string | null = null) {
    // Closing is the dialog's own call: not while pg_dump is writing.
    this.dialog.open<void, DumpDialogData>(DumpDialog, { data: { connection, schema }, disableClose: true })
  }
}

/**
 * pg_dump of a database or one schema into a file, with the user's own pg_dump (see Dumps on the
 * server). Shows which pg_dump it will use, or how to get one, then the progress until it's written.
 */
@Component({
  selector: 'y-dump-dialog',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [FormsModule],
  host: {
    class: 'flex w-[560px] max-w-[92vw] flex-col rounded-lg border border-line bg-raised shadow-xl',
    '(keydown.escape)': 'close()',
  },
  template: `
    <div class="flex items-baseline gap-3 border-b border-line px-5 py-3">
      <h2 class="text-[15px] font-medium">Dump {{ data.schema ? 'schema ' + data.schema : 'database' }}</h2>
      <span class="truncate text-[12px] text-muted"
        >{{ data.connection.name }} · {{ data.connection.database }}</span
      >
    </div>

    @if (!status()) {
      <div class="flex flex-col gap-4 p-5 text-[12.5px]">
        <div class="flex flex-col gap-1.5">
          <span class="text-muted">Contents</span>
          <div class="seg-group">
            @for (c of contents; track c.id) {
              <button class="seg" [class.seg-on]="content() === c.id" (click)="content.set(c.id)">
                {{ c.label }}
              </button>
            }
          </div>
        </div>

        <div class="flex flex-col gap-1.5">
          <span class="text-muted">Format</span>
          <div class="seg-group">
            @for (f of formats; track f.id) {
              <button class="seg" [class.seg-on]="format() === f.id" (click)="setFormat(f.id)">
                {{ f.label }}
              </button>
            }
          </div>
          <span class="text-[11.5px] text-faint">{{ formatHint() }}</span>
        </div>

        <div class="flex flex-col gap-1.5">
          <span class="text-muted">Save to</span>
          <div class="flex gap-2">
            <input
              class="field min-w-0 flex-1 font-mono text-[12px]"
              spellcheck="false"
              placeholder="C:\\Users\\you\\Documents\\db.sql"
              [ngModel]="path()"
              (ngModelChange)="path.set($event)"
            />
            <button class="btn" (click)="choose()">Choose…</button>
          </div>
        </div>

        <div class="flex flex-col gap-1.5">
          <span class="text-muted">pg_dump</span>
          @if (tool(); as t) {
            @if (t.found) {
              <span class="truncate text-[12px]" [title]="t.path ?? ''">
                {{ t.version }} · <span class="font-mono text-faint">{{ t.path }}</span>
              </span>
            } @else {
              <span class="text-[12px] text-warning">{{ t.error }}</span>
            }
          } @else {
            <span class="text-[12px] text-faint">Looking for pg_dump…</span>
          }
          @if (showToolPath()) {
            <input
              class="field font-mono text-[12px]"
              spellcheck="false"
              placeholder="Full path to pg_dump (leave empty to look for one)"
              [ngModel]="toolPath()"
              (ngModelChange)="toolPathChanged($event)"
            />
          } @else {
            <button
              class="self-start text-[11.5px] text-accent hover:underline"
              (click)="showToolPath.set(true)"
            >
              Use another pg_dump…
            </button>
          }
        </div>

        @if (error(); as e) {
          <p class="rounded bg-danger-bg px-3 py-2 whitespace-pre-wrap text-danger">{{ e }}</p>
        }
      </div>

      <div class="flex items-center gap-2 border-t border-line px-5 py-3">
        <span class="flex-1 text-[11.5px] text-faint"
          >The password goes to pg_dump privately, never on its command line.</span
        >
        <button class="btn" (click)="close()">Close</button>
        <button
          class="btn btn-primary"
          [disabled]="busy() || !path().trim() || !tool()?.found"
          (click)="start()"
        >
          {{ busy() ? 'Starting…' : 'Dump' }}
        </button>
      </div>
    } @else if (status(); as s) {
      <div class="flex flex-col gap-2 p-5 text-[12.5px]">
        @switch (s.state) {
          @case ('running') {
            <div class="font-medium">Dumping… {{ size(s.bytes) }} · {{ seconds(s.elapsedMs) }}</div>
            <div class="truncate font-mono text-[11.5px] text-muted" [title]="s.current ?? ''">
              {{ s.current ?? 'Connecting…' }}
            </div>
            @if (s.tables) {
              <div class="text-[11.5px] text-faint">
                {{ s.tables }} {{ s.tables === 1 ? 'table' : 'tables' }} written
              </div>
            }
          }
          @case ('done') {
            <div class="font-medium">Saved {{ size(s.bytes) }} in {{ seconds(s.elapsedMs) }}</div>
            <div class="font-mono text-[11.5px] break-all text-muted select-text">{{ s.path }}</div>
          }
          @case ('cancelled') {
            <div class="font-medium">Cancelled</div>
            <div class="text-[11.5px] text-faint">The partial file was deleted.</div>
          }
          @default {
            <div class="font-medium text-danger">The dump failed</div>
            <pre class="err">{{ s.error }}</pre>
            <div class="text-[11.5px] text-faint">The partial file was deleted.</div>
          }
        }
      </div>
      <div class="flex items-center justify-end gap-2 border-t border-line px-5 py-3">
        @if (s.state === 'running') {
          <button class="btn" (click)="cancel(s)">Cancel</button>
        } @else {
          @if (s.state === 'done') {
            <button class="btn" (click)="reveal(s)">Show in folder</button>
          } @else {
            <button class="btn" (click)="status.set(null)">Back</button>
          }
          <button class="btn btn-primary" (click)="ref.close()">Done</button>
        }
      </div>
    }
  `,
  styles: `
    .seg-group {
      display: flex;
      align-self: flex-start;
      border: 1px solid var(--border);
      border-radius: 4px;
      padding: 2px;
    }
    .seg {
      padding: 2px 10px;
      border-radius: 3px;
      color: var(--fg-muted);
    }
    .seg-on {
      background: var(--bg-selected);
      color: var(--fg);
    }
    .field {
      height: 28px;
      padding: 0 8px;
      border-radius: 4px;
      border: 1px solid var(--border-strong);
      background: var(--bg);
      color: var(--fg);
    }
    .err {
      margin: 0;
      max-height: 180px;
      overflow: auto;
      padding: 8px 10px;
      border-radius: 4px;
      background: var(--danger-bg);
      color: var(--danger);
      font: 11.5px/17px var(--font-mono);
      white-space: pre-wrap;
      user-select: text;
    }
    .btn {
      height: 30px;
      padding: 0 12px;
      border-radius: 4px;
      border: 1px solid var(--border-strong);
      background: var(--bg-raised);
      color: var(--fg);
      white-space: nowrap;
    }
    .btn:hover {
      background: var(--bg-hover);
    }
    .btn:disabled {
      opacity: 0.5;
    }
    .btn-primary {
      background: var(--accent);
      border-color: var(--accent);
      color: var(--accent-fg);
    }
    .btn-primary:hover {
      background: var(--accent);
      filter: brightness(1.08);
    }
  `,
})
export class DumpDialog {
  protected readonly ref = inject<DialogRef<void>>(DialogRef)
  protected readonly data = inject<DumpDialogData>(DIALOG_DATA)
  private readonly http = inject(HttpClient)
  private readonly session = inject(Session)
  private readonly destroyRef = inject(DestroyRef)

  protected readonly formats = FORMATS
  protected readonly contents = CONTENTS
  protected readonly format = signal<Format>(this.session.pref<Format>('dumpFormat', 'plain'))
  protected readonly content = signal<Content>('all')
  protected readonly path = signal('')
  protected readonly toolPath = signal(this.session.pref<string>('pgDumpPath', ''))
  protected readonly showToolPath = signal(!!this.toolPath())
  protected readonly tool = signal<ToolInfo | null>(null)
  protected readonly busy = signal(false)
  protected readonly error = signal<string | null>(null)
  protected readonly status = signal<DumpStatus | null>(null)

  private readonly toolPath$ = new Subject<string>()

  constructor() {
    this.toolPath$
      .pipe(
        debounceTime(300),
        switchMap((p) =>
          this.http.get<ToolInfo>('/api/dump/tool', { params: p.trim() ? { path: p.trim() } : {} }),
        ),
        takeUntilDestroyed(),
      )
      .subscribe((t) => this.tool.set(t))
    this.toolPath$.next(this.toolPath())
  }

  protected formatHint() {
    return FORMATS.find((f) => f.id === this.format())!.hint
  }

  /** The typed path follows the format's extension. */
  protected setFormat(f: Format) {
    this.format.set(f)
    this.session.setPref('dumpFormat', f)
    const ext = f === 'custom' ? '.dump' : '.sql'
    this.path.update((p) => p.replace(/\.(sql|dump)$/i, ext))
  }

  protected toolPathChanged(p: string) {
    this.toolPath.set(p)
    this.session.setPref('pgDumpPath', p.trim())
    this.tool.set(null)
    this.toolPath$.next(p)
  }

  protected choose() {
    this.http
      .post<{ hasWindow: boolean; path: string | null; suggested: string }>('/api/dump/choose', {
        connectionId: this.data.connection.id,
        schema: this.data.schema,
        format: this.format(),
      })
      .subscribe({
        next: (r) => {
          if (r.path) this.path.set(r.path)
          // No native dialog (yadbc in a browser): start the typed path from the suggested name.
          else if (!r.hasWindow && !this.path()) this.path.set(r.suggested)
        },
        error: (e) => this.error.set(message(e)),
      })
  }

  protected start() {
    this.busy.set(true)
    this.error.set(null)
    this.http
      .post<DumpStatus>('/api/dump', {
        connectionId: this.data.connection.id,
        schema: this.data.schema,
        format: this.format(),
        content: this.content(),
        path: this.path().trim(),
        pgDump: this.toolPath().trim() || null,
      })
      .subscribe({
        next: (s) => {
          this.busy.set(false)
          this.status.set(s)
          this.poll(s.id)
        },
        error: (e) => {
          this.busy.set(false)
          this.error.set(message(e))
        },
      })
  }

  private poll(id: string) {
    timer(500, 500)
      .pipe(
        switchMap(() => this.http.get<DumpStatus>(`/api/dump/${id}`)),
        takeWhile((s) => s.state === 'running', true),
        takeUntilDestroyed(this.destroyRef),
      )
      .subscribe((s) => this.status.set(s))
  }

  protected cancel(s: DumpStatus) {
    this.http.delete(`/api/dump/${s.id}`).subscribe()
  }

  protected reveal(s: DumpStatus) {
    this.http.post(`/api/dump/${s.id}/reveal`, {}).subscribe()
  }

  /** Esc and Close: not while pg_dump is still writing (Cancel is there for that). */
  protected close() {
    if (this.status()?.state !== 'running') this.ref.close()
  }

  protected size(bytes: number) {
    if (bytes < 1024) return `${bytes} B`
    const units = ['KB', 'MB', 'GB', 'TB']
    let v = bytes / 1024
    let i = 0
    while (v >= 1024 && i < units.length - 1) {
      v /= 1024
      i++
    }
    return `${v.toFixed(v < 10 ? 1 : 0)} ${units[i]}`
  }

  protected seconds(ms: number) {
    const s = Math.round(ms / 1000)
    return s < 60 ? `${s} s` : `${Math.floor(s / 60)} min ${s % 60} s`
  }
}

function message(e: unknown): string {
  if (e instanceof HttpErrorResponse) return e.error?.error ?? e.message
  return e instanceof Error ? e.message : String(e)
}
