# Resolution message flow (cross-session Maya / Leo example)

![Resolution message flow](./resolution-message-flow.jpg)

[Edit source](./resolution-message-flow.mmd)

Session A writes Maya’s profile. Session B independently says "Leo's father is Maya". The `ReconcilerActor` — seeded by `MentionObserved` and `SessionSummary` messages — fans out a `ResolveCandidate` to `res:<proj>:maya`, which runs the signal ensemble, stores a soft link, and emits an ingest intent that rewrites the mention site in `leo/relationships.md`. Later evidence pushes confidence past the hard threshold, triggering auto-promotion and a second, canonical ingest intent.
