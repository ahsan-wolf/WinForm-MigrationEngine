import { createContext, type ReactNode } from 'react';

/** Which caption buttons a window shows (WinForms ControlBox / MinimizeBox / MaximizeBox). All default to true. */
export interface WfCaptionFlags { controlBox?: boolean; minimizeBox?: boolean; maximizeBox?: boolean }

/** Set by a dialog frame so a `WfForm` inside it reports its flags to the frame's caption instead of drawing a second one. */
export const WfFrameContext = createContext<{ setFlags(flags: WfCaptionFlags): void } | null>(null);

export interface WfCaptionBarProps extends WfCaptionFlags {
  title?: string; className?: string; icon?: ReactNode;
  minimized: boolean; maximized: boolean;
  onMinimize(): void; onMaximize(): void; onClose(): void;
}

/**
 * The title bar of a window: title on the left, minimize / maximize (restore) / close on the right. It is `position: sticky` (see wf.css), so it
 * stays at the top while the content scrolls. Double-clicking the title toggles maximize, like a window.
 */
export function WfCaptionBar({ title, className, icon, controlBox = true, minimizeBox = true, maximizeBox = true, minimized, maximized, onMinimize, onMaximize, onClose }: WfCaptionBarProps) {
  return (
    <header className={`wf-caption${className ? ` ${className}` : ''}`}>
      <span className="wf-caption-title" onDoubleClick={() => { if (controlBox && maximizeBox) onMaximize(); }}>{icon}{title ?? ''}</span>
      {controlBox && (
        <span className="wf-caption-buttons">
          {minimizeBox && <button type="button" className="wf-caption-btn wf-caption-min" aria-label={minimized ? 'Restore' : 'Minimize'} title={minimized ? 'Restore' : 'Minimize'} onClick={onMinimize}>{minimized ? '▭' : '–'}</button>}
          {maximizeBox && <button type="button" className="wf-caption-btn wf-caption-max" aria-label={maximized ? 'Restore' : 'Maximize'} title={maximized ? 'Restore' : 'Maximize'} onClick={onMaximize}>{maximized ? '❐' : '□'}</button>}
          <button type="button" className="wf-caption-btn wf-caption-close" aria-label="Close" title="Close" onClick={onClose}>×</button>
        </span>
      )}
    </header>
  );
}
