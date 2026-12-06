---
status: accepted
---

# Application look: theme tokens plus platform layout templates, no custom CSS

Each Application has its own Theme: logo and favicon, primary and secondary colours from a contrast-checked palette, a font from the platform's bundled set, corner radius, density, light/dark mode, and its name in Arabic and English. Each Application also picks one of a small set of platform-provided Layout Templates (e.g. sidebar, top bar, portal). The platform applies the Theme to every Component, so WCAG 2.2 AA contrast and Arabic RTL hold automatically.

Custom CSS is not allowed: CSS alone can exfiltrate typed values through attribute selectors and remote URLs, hide actions such as Reject, or fake read-only fields. New Layout Templates are added by Platform Developers through normal software releases.

## Forms

Form.io renders Bootstrap 5 markup. Bootstrap 5 CSS (including its official RTL build) is bundled locally and scoped to the Form area so it cannot clash with Tailwind; the platform sets Bootstrap's CSS variables (colours, font, radius, spacing) from the Application's Theme tokens. Forms look close to, not pixel-identical with, the shadcn/ui screens. A custom Form.io template pack rendering shadcn/Tailwind markup was deferred as maintenance-heavy.

## Considered Options

- Theme tokens only: safe, but Applications look too alike.
- Theme tokens plus custom CSS: maximum freedom, but it reintroduces designer code with data-leak and accessibility risks.

## Research

- [form-engines](../research/form-engines.md)
