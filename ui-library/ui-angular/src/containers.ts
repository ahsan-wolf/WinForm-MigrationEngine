import { afterNextRender, Component, effect, inject, input, output, signal } from '@angular/core';
import { WF_DIALOG_FRAME, WfDialogService } from './dialog';

const HOST = { style: 'display: contents' } as const;
const cls = (base: string, extra: string | undefined): string => (extra ? `${base} ${extra}` : base);

/**
 * Screen root with a window caption (title + minimize / maximize / close, sticky at the top). Minimize collapses the form to its caption, maximize fills the
 * viewport (both toggle back). Inside a dialog the dialog's own caption is used and this form only reports its flags.
 * Enter / Escape click the accept / cancel button by id (WinForms AcceptButton / CancelButton).
 */
@Component({
  selector: 'wf-form',
  standalone: true,
  host: HOST,
  template: `<section [attr.id]="controlId()" [attr.aria-label]="title()" [class]="cls('wf-form' + (minimized() ? ' wf-form-min' : '') + (maximized() ? ' wf-form-max' : ''), className())" (keydown)="onKey($event)">
      @if (!frame && (title() || controlBox() !== false)) {
        <header class="wf-caption wf-form-title">
          <span class="wf-caption-title" (dblclick)="toggleMax()">{{ title() }}</span>
          @if (controlBox() !== false) {
            <span class="wf-caption-buttons">
              @if (minimizeBox() !== false) { <button type="button" class="wf-caption-btn wf-caption-min" [attr.aria-label]="minimized() ? 'Restore' : 'Minimize'" [title]="minimized() ? 'Restore' : 'Minimize'" (click)="toggleMin()">{{ minimized() ? '▭' : '–' }}</button> }
              @if (maximizeBox() !== false) { <button type="button" class="wf-caption-btn wf-caption-max" [attr.aria-label]="maximized() ? 'Restore' : 'Maximize'" [title]="maximized() ? 'Restore' : 'Maximize'" (click)="toggleMax()">{{ maximized() ? '❐' : '□' }}</button> }
              <button type="button" class="wf-caption-btn wf-caption-close" aria-label="Close" title="Close" (click)="close()">×</button>
            </span>
          }
        </header>
      }
      <div class="wf-form-content"><ng-content /></div>
    </section>`,
})
export class WfForm {
  title = input<string | undefined>();
  acceptButtonId = input<string | undefined>();
  cancelButtonId = input<string | undefined>();
  controlBox = input<boolean | undefined>(true);
  minimizeBox = input<boolean | undefined>(true);
  maximizeBox = input<boolean | undefined>(true);
  controlId = input<string | undefined>();
  className = input<string | undefined>();
  wfLoad = output<void>();
  /** The caption's close button: emits, then `WfDialogService.close()` (closes the dialog this form is shown in, or leaves the page). */
  wfClose = output<void>();
  protected cls = cls;
  protected frame = inject(WF_DIALOG_FRAME, { optional: true });
  private dialog = inject(WfDialogService, { optional: true });
  protected minimized = signal(false);
  protected maximized = signal(false);

  constructor() {
    // Form.Load runs once, after the first render.
    afterNextRender(() => this.wfLoad.emit());
    // Inside a dialog the dialog's caption is used: report the flags to it.
    effect(() => this.frame?.setFlags({ controlBox: this.controlBox(), minimizeBox: this.minimizeBox(), maximizeBox: this.maximizeBox() }));
  }

  protected toggleMin(): void { this.minimized.update((m) => !m); this.maximized.set(false); }
  protected toggleMax(): void { if (this.controlBox() === false || this.maximizeBox() === false) return; this.maximized.update((m) => !m); this.minimized.set(false); }
  protected close(): void { this.wfClose.emit(); this.dialog?.close(); }

  protected onKey(e: KeyboardEvent): void {
    const target = e.key === 'Enter' ? this.acceptButtonId() : e.key === 'Escape' ? this.cancelButtonId() : undefined;
    const tag = (e.target as HTMLElement).tagName;
    if (target && tag !== 'TEXTAREA' && tag !== 'BUTTON') document.getElementById(target)?.click();
  }
}

@Component({
  selector: 'wf-panel',
  standalone: true,
  host: HOST,
  template: `@if (visible()) { <div [attr.id]="controlId()" [class]="cls('wf-panel' + (scroll() ? ' wf-panel-scroll' : ''), className())"><ng-content /></div> }`,
})
export class WfPanel {
  visible = input<boolean | undefined>(true);
  scroll = input<boolean | undefined>(false);
  controlId = input<string | undefined>();
  className = input<string | undefined>();
  /** A user control's Load event: runs once, after the first render. */
  wfLoad = output<void>();
  protected cls = cls;

  constructor() {
    afterNextRender(() => this.wfLoad.emit());
  }
}

/** Titled group of controls (WinForms GroupBox): a fieldset with a legend; `disabled` disables everything inside. */
@Component({
  selector: 'wf-group-box',
  standalone: true,
  host: HOST,
  template: `@if (visible()) {
      <fieldset [attr.id]="controlId()" [class]="cls('wf-groupbox', className())" [disabled]="!!disabled()">
        @if (title()) { <legend>{{ title() }}</legend> }
        <ng-content />
      </fieldset>
    }`,
})
export class WfGroupBox {
  title = input<string | undefined>();
  visible = input<boolean | undefined>(true);
  disabled = input<boolean | undefined>(false);
  controlId = input<string | undefined>();
  className = input<string | undefined>();
  protected cls = cls;
}

/** Two panes: mark the children `first` and `second`. `splitterDistance` (px) sizes the first pane; the second takes the rest. */
@Component({
  selector: 'wf-split',
  standalone: true,
  host: HOST,
  template: `<div [attr.id]="controlId()" role="group" [class]="cls('wf-split wf-split-' + orientation(), className())">
      <div class="wf-split-first" [style.flex]="splitterDistance() ? '0 0 ' + splitterDistance() + 'px' : null"><ng-content select="[first]" /></div>
      <div class="wf-splitter" aria-hidden="true"></div>
      <div class="wf-split-second"><ng-content select="[second]" /></div>
    </div>`,
})
export class WfSplit {
  orientation = input<'horizontal' | 'vertical'>('vertical');
  splitterDistance = input<number | undefined>();
  controlId = input<string | undefined>();
  className = input<string | undefined>();
  protected cls = cls;
}

@Component({
  selector: 'wf-split-pane',
  standalone: true,
  host: HOST,
  template: `<div [class]="cls('wf-split-pane', className())"><ng-content /></div>`,
})
export class WfSplitPane {
  className = input<string | undefined>();
  protected cls = cls;
}

@Component({
  selector: 'wf-status-bar',
  standalone: true,
  host: HOST,
  template: `<footer [attr.id]="controlId()" role="status" [class]="cls('wf-statusbar', className())"><ng-content /></footer>`,
})
export class WfStatusBar {
  controlId = input<string | undefined>();
  className = input<string | undefined>();
  protected cls = cls;
}
