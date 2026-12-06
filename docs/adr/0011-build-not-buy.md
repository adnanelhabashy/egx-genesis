---
status: accepted
---

# Build EGX Genesis rather than buy or adapt a low-code product

EGX will build its own platform instead of adopting a self-hosted low-code/BPM product (e.g. Joget, Flowable, Bonita, ProcessMaker, Appsmith/ToolJet) or deferring the platform until several hand-built applications exist. The deciding needs are full control over Arabic/RTL, offline operation, EGX security and isolation rules, runtime-published Endpoints and pinned Workflow versions. No formal product evaluation was run before this decision; that was a conscious choice, accepting the risk that a product could have covered much of the scope at lower cost.

## Consequences

EGX owns the custom modules listed in spec §18.1 (studio and runtime, workflow translation, form policy, publishing, data gateway, authorization, audit, Task Inbox) for the life of the platform. Delivery is staffed accordingly (spec §22.1).
