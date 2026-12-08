// Minimal custom Attachment component (issue #46, ADR-0003/0028): proves the
// `Formio.use` registration pattern works offline and in RTL. Form.io's own
// File component is premium and is not used (ADR-0050); the real component
// will upload through the scan pipeline in a later phase.
import { Components, Formio } from '@formio/js/form'

// One documented unchecked cast: @formio/js ships `any`-typed declarations, so
// the base class comes from the runtime registry under a minimal constructable
// type. No other casts live in this module.
const TextFieldBase = Components.components
  .textfield as unknown as abstract new (component: unknown, options: unknown, data: unknown) => object

class AttachmentComponent extends TextFieldBase {
  static get builderInfo() {
    return {
      title: 'مرفق (Attachment)',
      icon: 'bi-paperclip',
      group: 'basic',
      weight: 70,
      schema: { type: 'attachment' },
    }
  }

  static schema() {
    return {
      type: 'attachment',
      input: true,
      key: 'attachment',
      label: 'مرفق (Attachment)',
      placeholder: 'اسم الملف بعد الفحص',
      defaultValue: '',
    }
  }
}

/** Registers the Attachment component platform-wide (ADR-0003 custom pattern). */
export function registerAttachmentComponent(): void {
  const plugin = { components: { attachment: AttachmentComponent } };
  // oxlint-disable-next-line react-hooks/rules-of-hooks -- Formio.use is Form.io's plugin API, not a React hook
  Formio.use(plugin);
}
