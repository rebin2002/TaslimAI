import type { MovieMissingInsertDecision, MovieMissingInsertPlan, MovieMissingInsertProposal, MovieTakeSelectRecord, MovieTimelineRevision } from "./api";

export type MovieSourceRange = { sourceInMilliseconds: number; sourceOutMilliseconds: number };
type Revision = Pick<MovieTimelineRevision, "id" | "revisionNumber">;
export type MovieInsertProposalIdentity = Pick<MovieMissingInsertProposal, "id" | "gapId">;

export function matchesInsertRevision(item: Pick<MovieMissingInsertPlan, "timelineRevisionId" | "timelineRevisionNumber">, revision: Revision | null | undefined) {
  return !!revision && item.timelineRevisionId === revision.id && item.timelineRevisionNumber === revision.revisionNumber;
}

export function selectsForRange(records: MovieTakeSelectRecord[], takeId: string, range: MovieSourceRange) {
  return records.filter((record) =>
    record.movieTakeId === takeId &&
    record.startMilliseconds === range.sourceInMilliseconds &&
    record.endMilliseconds === range.sourceOutMilliseconds,
  );
}

// A decision is usable only when the caller chose its exact server proposal and gap.
// Revision, take, range, and duration alone are not unique when a source can fill
// more than one destination gap.
export function resolveInsertSelection(
  records: MovieTakeSelectRecord[],
  takeId: string,
  range: MovieSourceRange,
  decisions: MovieMissingInsertDecision[],
  revision: Revision | null | undefined,
  proposal: MovieInsertProposalIdentity,
) {
  const matching = selectsForRange(records, takeId, range);
  const approved = matching.filter((record) => record.status === "Approved");
  const drafts = matching.filter((record) => record.status === "Draft");
  const pending = drafts[0] ?? null;
  for (const decision of decisions) {
    if (decision.proposalId !== proposal.id || decision.gapId !== proposal.gapId) continue;
    if (!matchesInsertRevision(decision, revision) || decision.anchorTakeId !== takeId) continue;
    if (decision.status !== "PendingReview" && decision.status !== "Approved") continue;
    const select = approved.find((record) =>
      record.durationMilliseconds === decision.durationMilliseconds &&
      (!decision.anchorSelectId || decision.anchorSelectId === record.id) &&
      (!decision.selectedSelectId || decision.selectedSelectId === record.id) &&
      (decision.status !== "Approved" || (decision.selectedTakeId === takeId && decision.selectedSelectId === record.id)),
    );
    if (select) return { approved: select, pending, decision };
    // A pending range can be reviewed before the decision is approved.
    if (decision.status === "PendingReview" && !decision.selectedSelectId) {
      const draft = drafts.find((record) => record.durationMilliseconds === decision.durationMilliseconds &&
        (!decision.anchorSelectId || decision.anchorSelectId === record.id));
      if (draft) return { approved: null, pending: draft, decision };
    }
  }
  return { approved: approved[0] ?? null, pending, decision: null };
}
