# ServiceNow Store certification: what is known (REOS-169 research item)

Status: **partial.** The detailed certification criteria sit behind the ServiceNow partner login (Technology Partner Program portal, Store Publisher Portal knowledge base), which this research could not read. What follows is what public pages say, and what is therefore still to find out. Searched 2026-12-03.

## Do we need the Store at all?
Not for REOS-169. ReleaseOS talks to a customer's instance from **outside** it, over the REST API (`sn_chg_rest`), with an OAuth client the customer's administrator creates in their own Application Registry. Nothing is installed on the instance, so there is nothing to certify for the write-back to work. Store certification matters only if ReleaseOS later ships **an application that runs inside ServiceNow** (a scoped app, a spoke, a UI in the instance), or if a customer's procurement asks for a Store listing.

## What the public pages say a certified Store app goes through
- Two separate reviews: an **app review** (security, performance, platform stability, user experience, the installation process) and a **listing review**. Progress is followed on the Certify tab of the Store Publisher Portal.
- A **technical review** that includes a security review, an integration review, installation testing and a check that end-user documentation exists; a mix of many automated and some manual tests.
- Submissions need a **design document**, a **test plan with results** (both for the certification team) and a customer-facing **installation guide**.
- **Recertification** is needed for a new app version with code changes and again on a newer ServiceNow release.
- Listing an app needs **Build Partner** status.
- A security scan (the instance's Scan Engine "security" definitions) is part of it; the published list of scan checks is on ServiceNow's docs site.

## Not found, to ask a ServiceNow partner manager
1. The current complete checklist and whether an *external* integration with no on-instance code is listed or certified at all.
2. Cost, review time and the Build Partner entry requirements.
3. Whether the "Certification Acceleration" change reported on the community pages applies to us.
4. Which ServiceNow releases must be tested for a listing (the family releases twice a year).

## Consequence for the build
The write-back is built so that nothing of ours is installed in a customer instance: the customer creates the OAuth client and picks the change model, and can revoke the client at any time. If a Store app is ever wanted, it is a separate story with its own design document and test plan.

## Sources
- [Guide to getting your app certified (ServiceNow Community)](https://www.servicenow.com/community/app-publisher-blog/guide-to-getting-your-app-certified-and-certification/ba-p/2477630)
- [Top ten failed certification checks (ServiceNow Community)](https://www.servicenow.com/community/app-publisher-blog/top-ten-failed-certification-checks/ba-p/2477461)
- [Recertifying your app for new ServiceNow releases (ServiceNow Community)](https://www.servicenow.com/community/app-publisher-blog/recertifying-your-app-for-new-servicenow-releases/ba-p/2477648)
- [Getting your app ready for ServiceNow Store certification (ServiceNow Community)](https://www.servicenow.com/community/creatorcon-blogs/getting-your-app-ready-for-servicenow-store-certification/ba-p/2331726)
- [Scan Engine definitions: Security (ServiceNow docs)](https://www.servicenow.com/docs/r/impact/scan-engine-definitions-security.html)
