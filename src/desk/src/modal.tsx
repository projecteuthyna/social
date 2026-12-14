import type { ComponentChildren } from 'preact';
import { useEffect, useRef } from 'preact/hooks';
import { Icon } from './icons';

/** A dialog over the page. Escape and the close button both close it. */
export function Modal({ title, onClose, children, wide }: { title: string; onClose: () => void; children: ComponentChildren; wide?: boolean }) {
  const dialog = useRef<HTMLDialogElement>(null);
  useEffect(() => {
    const element = dialog.current;
    if (element && !element.open) {
      element.showModal();
    }
    return () => element?.close();
  }, []);
  return (
    <dialog
      ref={dialog} class={`modal ${wide ? 'modal-wide' : ''}`} aria-label={title}
      onCancel={e => { e.preventDefault(); onClose(); }}
      onClick={e => { if (e.target === dialog.current) { onClose(); } }}>
      <div class="modal-head">
        <h2 class="title-md">{title}</h2>
        <button class="act" aria-label="Close" onClick={onClose}><Icon name="x" /></button>
      </div>
      {children}
    </dialog>
  );
}
