# GitHub Marketplace listing: prerequisites (REOS-170)

Recorded so a listing is not started blind. Nothing here is built; it is what GitHub requires, as of its documentation on 2026-12-03 (check [Requirements for listing an app](https://docs.github.com/en/apps/github-marketplace/creating-apps-for-github-marketplace/requirements-for-listing-an-app) before acting).

| Prerequisite | Applies to | Notes |
|---|---|---|
| The App is owned by an **organisation**, and the publisher has owner permissions in it | any listing that offers paid plans | an App owned by a personal account is transferred first |
| **Verified publisher** organisation | **paid plans** (free listings need no verification) | verification checks that GitHub can contact the publisher, two-factor authentication is required for the organisation, and its domain is verified |
| About **100 installations** | paid GitHub Apps (guidance in GitHub's docs: "should have") | 200 users for a paid OAuth app |
| Handle **marketplace purchase events** (purchase, upgrade, downgrade, cancellation, free trial) | paid plans | a webhook ReleaseOS does not have; it would be a separate story |
| Pricing in US dollars, monthly and yearly; up to 10 plans; 14-day free trials | paid plans | |
| A free plan cannot be listed if a paid service is offered outside the Marketplace | free listings | add a paid plan once the paid requirements are met |
| A **read-only** App with the narrowest permissions and a plain description | all listings | ReleaseOS asks for `metadata`, `pull_requests` and `contents`, all read (`docs/GITHUB_APP.md`); GitHub reviews requested permissions |

Not decided: whether to list at all (a private, per-organisation App needs no listing), and how a Marketplace App with one webhook address would route to a workspace (Q-170a).
