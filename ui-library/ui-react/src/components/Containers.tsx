import { Children, useContext, useEffect, useState, type KeyboardEventHandler, type MouseEventHandler, type ReactNode } from 'react';
import { WfCaptionBar, WfFrameContext, type WfCaptionFlags } from './Caption';
import { useWfDialogOptional } from './Dialog';

const cls = (base: string, extra?: string): string => (extra ? `${base} ${extra}` : base);

export interface WfFormProps extends WfCaptionFlags {
  title?: string; acceptButtonId?: string; cancelButtonId?: string; onLoad?: () => void;
  onKeyDown?: KeyboardEventHandler<HTMLElement>; onKeyUp?: KeyboardEventHandler<HTMLElement>; onKeyPress?: KeyboardEventHandler<HTMLElement>;
  onMouseDown?: MouseEventHandler<HTMLElement>; onMouseUp?: MouseEventHandler<HTMLElement>; onMouseMove?: MouseEventHandler<HTMLElement>;
  onClick?: MouseEventHandler<HTMLElement>; onDoubleClick?: MouseEventHandler<HTMLElement>;
  /** The caption's close button. Default: `dialog.close()` (closes the dialog this form is shown in, or leaves the page). */
  onClose?: () => void;
  id?: string; className?: string; children?: ReactNode;
}
/**
 * Screen root with a window caption (title + minimize / maximize / close, sticky at the top). Minimize collapses the form to its caption, maximize fills the
 * viewport (both toggle back). Inside a dialog the dialog's own caption is used and this form only reports its ControlBox / MinimizeBox / MaximizeBox flags.
 * Enter / Escape click the accept / cancel button by id (WinForms AcceptButton / CancelButton).
 */
export function WfForm({ title, acceptButtonId, cancelButtonId, onLoad, onClose, onKeyDown, onKeyUp, onKeyPress, onMouseDown, onMouseUp, onMouseMove, onClick, onDoubleClick, controlBox = true, minimizeBox = true, maximizeBox = true, id, className, children }: WfFormProps) {
  const frame = useContext(WfFrameContext);
  const dialog = useWfDialogOptional();
  const [minimized, setMinimized] = useState(false);
  const [maximized, setMaximized] = useState(false);

  useEffect(() => { onLoad?.(); // eslint-disable-next-line react-hooks/exhaustive-deps -- Form.Load runs once on mount
  }, []);
  useEffect(() => { frame?.setFlags({ controlBox, minimizeBox, maximizeBox }); }, [frame, controlBox, minimizeBox, maximizeBox]);

  const close = () => (onClose ? onClose() : dialog?.close());
  return (
    <section id={id} aria-label={title} className={cls(`wf-form${minimized ? ' wf-form-min' : ''}${maximized ? ' wf-form-max' : ''}`, className)}
             onKeyDown={e => {
             onKeyDown?.(e);
             if (e.defaultPrevented) return;
               const target = e.key === 'Enter' ? acceptButtonId : e.key === 'Escape' ? cancelButtonId : undefined;
               const tag = (e.target as HTMLElement).tagName;
               if (target && tag !== 'TEXTAREA' && tag !== 'BUTTON') document.getElementById(target)?.click();
           }}
           onKeyUp={onKeyUp} onKeyPress={onKeyPress} onMouseDown={onMouseDown} onMouseUp={onMouseUp}
           onMouseMove={onMouseMove} onClick={onClick} onDoubleClick={onDoubleClick}>
      {!frame && (title || controlBox) && (
        <WfCaptionBar className="wf-form-title" title={title} controlBox={controlBox} minimizeBox={minimizeBox} maximizeBox={maximizeBox}
                      minimized={minimized} maximized={maximized}
                      onMinimize={() => { setMinimized(m => !m); setMaximized(false); }} onMaximize={() => { setMaximized(m => !m); setMinimized(false); }} onClose={close} />
      )}
      <div className="wf-form-content">{children}</div>
    </section>
  );
}

export interface WfPanelProps { visible?: boolean; scroll?: boolean; onLoad?: () => void; id?: string; className?: string; children?: ReactNode }
/** Plain region. `onLoad` (a user control's Load event) runs once when the panel first mounts. */
export function WfPanel({ visible = true, scroll, onLoad, id, className, children }: WfPanelProps) {
  useEffect(() => { onLoad?.(); // eslint-disable-next-line react-hooks/exhaustive-deps -- UserControl.Load runs once on mount
  }, []);
  if (!visible) return null;
  return <div id={id} className={cls(`wf-panel${scroll ? ' wf-panel-scroll' : ''}`, className)}>{children}</div>;
}

export interface WfGroupBoxProps { title?: string; visible?: boolean; disabled?: boolean; id?: string; className?: string; children?: ReactNode }
/** Titled group of controls (WinForms GroupBox): a fieldset with a legend; `disabled` disables everything inside. */
export function WfGroupBox({ title, visible = true, disabled, id, className, children }: WfGroupBoxProps) {
  if (!visible) return null;
  return (
    <fieldset id={id} className={cls('wf-groupbox', className)} disabled={disabled}>
      {title && <legend>{title}</legend>}
      {children}
    </fieldset>
  );
}

export interface WfSplitProps {
  orientation?: 'horizontal' | 'vertical'; splitterDistance?: number; id?: string; className?: string; children?: ReactNode;
}
/** Two panes. `splitterDistance` (px) sizes the first pane; the second takes the rest. */
export function WfSplit({ orientation = 'vertical', splitterDistance, id, className, children }: WfSplitProps) {
  const panes = Children.toArray(children);
  return (
    <div id={id} role="group" className={cls(`wf-split wf-split-${orientation}`, className)}>
      <div className="wf-split-first" style={splitterDistance ? { flex: `0 0 ${splitterDistance}px` } : undefined}>{panes[0]}</div>
      <div className="wf-splitter" aria-hidden="true" />
      <div className="wf-split-second">{panes.slice(1)}</div>
    </div>
  );
}

export function WfSplitPane({ children, className }: { children?: ReactNode; className?: string }) {
  return <div className={cls('wf-split-pane', className)}>{children}</div>;
}

export function WfStatusBar({ children, id, className }: { children?: ReactNode; id?: string; className?: string }) {
  return <footer id={id} role="status" className={cls('wf-statusbar', className)}>{children}</footer>;
}
