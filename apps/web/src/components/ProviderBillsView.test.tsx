// @vitest-environment jsdom
import { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api";
import { billApi, type BillDetail } from "@/lib/providerBillApi";
import { ProviderBillsView } from "./ProviderBillsView";

vi.mock("./AuthProvider", () => ({ useAuth: () => ({ user: { id: "staff", isAdmin: false } }) }));
vi.mock("./LocaleProvider", async () => {
  const { translate } = await import("@/lib/i18n");
  return { useLocale: () => ({ languagePackId:"en", t:(k:string,args?:Record<string,string>) => translate("en",k,args) }) };
});
vi.mock("@/lib/providerBillApi", async original => ({
  ...await original<typeof import("@/lib/providerBillApi")>(), billApi: {
    scopes:vi.fn(),list:vi.fn(),get:vi.fn(),create:vi.fn(),resolve:vi.fn(),void:vi.fn(),refresh:vi.fn(),
    match:vi.fn(),evidence:vi.fn(),breakdown:vi.fn(),
  },
}));
const accountKey="provider:"+"1234567890a".repeat(6);
const detail: BillDetail = {
  bill:{ id:"bill-42",revision:"r1",accountKey,provider:"provider",invoiceReference:"INV-42",invoiceDate:"2026-11-30",periodStart:"2026-11-01",
    periodEnd:"2026-11-30",evidenceReference:"Source doc",billedUsageUsd:1020,creditUsd:20,taxUsd:10,otherChargesUsd:5,invoiceTotalUsd:1015,confirmedUsd:980,
    varianceUsd:40,reviewStatus:"open",resolvedAt:null,resolvedBy:null,resolutionNote:null,resolutionEvidence:null,voidedAt:null,voidedBy:null,
    voidNote:null,voidEvidence:null,erpInvoiceName:null,erpUrl:null,erpCheckedAt:null,erpPaymentStatus:null,erpOutstandingUsd:null },
  usage:{confirmedUsd:980,reportedUsd:400,estimatedUsd:20,confirmedCount:3,estimatedCount:2,unresolvedCount:2,
    unscopedAttemptCount:0,unscopedLedgerCount:0,unallocatedRecordedUsd:0,evidenceVersion:"v1"},
  reviewedLineComparisons:[{day:"2026-11-03",model:"local-model",invoicedUsd:70,confirmedUsd:null,varianceUsd:null,confirmedCount:0,unresolvedCount:1}],
  unitemizedBilledUsd:950,unallocatedVarianceUsd:40,
};
const bill=detail.bill;
let node:HTMLDivElement, root:Root;
beforeEach(()=>{vi.resetAllMocks();vi.stubGlobal("IS_REACT_ACT_ENVIRONMENT",true);node=document.createElement("div");document.body.appendChild(node);root=createRoot(node);});
afterEach(async()=>{await act(async()=>root.unmount());node.remove();vi.unstubAllGlobals();});
function btn(name:string) {
  const item=[...node.querySelectorAll("button")].find(b=>b.textContent?.trim()===name);
  if(!item) throw Error("Missing button "+name);
  return item;
}
const click=(name:string)=>act(async()=>btn(name).click());
async function render(canReconcile:boolean,d=detail){
  vi.mocked(billApi.list).mockResolvedValue({bills:[d.bill],totalCount:1,capabilities:{canView:true,canReconcile,canCreateDrafts:false,canManageAccess:false}});
  vi.mocked(billApi.get).mockResolvedValue(d);
  await act(async()=>root.render(<ProviderBillsView/>));
}
const fill=(f:ParentNode,name:string,value:string)=>{f.querySelector<HTMLInputElement>('[name="'+name+'"]')!.value=value;};
const submit=(f:HTMLFormElement)=>act(async()=>{f.dispatchEvent(new Event("submit",{bubbles:true,cancelable:true}));});

it("shows account usage and attribution, keeps unknown line amounts unknown and limits a reader to inspection",async()=>{
  await render(false);await click("INV-42");
  expect(node.textContent).toContain("local-model");expect(node.textContent).toContain("$40.00");expect(node.querySelector("form")).toBeNull();
  vi.mocked(billApi.evidence).mockResolvedValue({totalCount:1,items:[{attemptId:"attempt-2",jobId:"job-11",feature:"research",model:"model-A",
    userId:"user-91",workspaceId:"workspace-11",userDisplayName:"Example researcher",workspaceName:"Research team",
    startedAt:"2026-11-03T01:00:00Z",evidenceKind:"Unknown",amountUsd:null}]});
  await click("Inspect usage records");
  expect(node.textContent).toContain("user-91");expect(node.textContent).toContain("Example researcher");expect(node.textContent).toContain("Research team");
  expect(node.textContent).toContain("Unknown");expect(node.querySelector('a[href="/account/admin/finance/provider-bills/wallets"]')).not.toBeNull();
});
it("submits the full selected account, original source document and original precision of itemized amounts",async()=>{
  vi.mocked(billApi.scopes).mockResolvedValue([{provider:"provider",accountKey}]);vi.mocked(billApi.create).mockResolvedValue(detail);
  await render(true);await click("Record invoice");await click("Add invoice line");
  const f=node.querySelector("form")!;
  for(const [k,v] of Object.entries({scope:accountKey,invoiceReference:"INV-42",invoiceDate:"2026-11-30",periodStart:"2026-11-01",periodEnd:"2026-11-30",
    evidenceReference:"Receipt 42",billedUsageUsd:"1020.00",creditUsd:"20.00",taxUsd:"10.00",otherChargesUsd:"5.00",day1:"2026-11-03",model1:"model",amount1:"9.00000001"})) fill(f,k,v);
  await submit(f);
  expect(billApi.create).toHaveBeenCalledWith(expect.objectContaining({accountKey,billedUsageUsd:"1020.00",creditUsd:"20.00",taxUsd:"10.00",otherChargesUsd:"5.00",invoiceLines:[{day:"2026-11-03",model:"model",amountUsd:"9.00000001"}]}));
  expect(node.textContent).toContain("Invoice recorded.");
});
it("requires refresh of stale costs before review and sends the refreshed revision",async()=>{
  const newer={...detail.usage,confirmedUsd:1000,evidenceVersion:"v2"};
  await render(true,{...detail,currentUsage:newer});await click("INV-42");
  expect(btn("Record review").matches(":disabled")).toBe(true);
  vi.mocked(billApi.refresh).mockResolvedValue({...detail,bill:{...bill,revision:"r2",varianceUsd:20},usage:newer});
  await click("Refresh comparison");
  const f=btn("Record review").closest("form")!;
  fill(f,"note","Discount checked");fill(f,"evidence","Ref2");
  vi.mocked(billApi.resolve).mockResolvedValue({...detail,bill:{...bill,reviewStatus:"exceptionReviewed",resolutionNote:"Discount checked"}});
  await submit(f);expect(billApi.resolve).toHaveBeenCalledWith(bill.id,{revision:"r2",note:"Discount checked",evidenceReference:"Ref2"});expect(node.textContent).toContain("Discount checked");
});
it("marks the last ERP balance as historical after a failed verification and protects linked records from voiding",async()=>{
  const name="PINV (1)",url="https://taslimai.frappe.cloud/desk/purchase-invoice/PINV%20%281%29";
  await render(true,{...detail,bill:{...bill,reviewStatus:"exceptionReviewed",erpInvoiceName:name,erpUrl:url,erpCheckedAt:"2026-12-02T00:00:00Z",
    erpOutstandingUsd:25,erpPaymentStatus:"partiallySettled"}});
  await click("INV-42");expect(node.querySelector('a[href="'+url+'"]')).not.toBeNull();
  vi.mocked(billApi.match).mockRejectedValueOnce(new ApiError(409,"Changed",undefined,"ERP_INVOICE_NOT_SUBMITTED"));
  await click("Refresh ERPNext status");expect(node.textContent).toContain("last successful verification");expect(node.textContent).toContain("$25.00");expect(node.querySelector("summary")).toBeNull();
});
it("clears cached finance records when write access is revoked",async()=>{
  await render(true);await click("INV-42");vi.mocked(billApi.refresh).mockRejectedValueOnce(new ApiError(403,"Forbidden"));
  await click("Refresh comparison");expect(node.textContent).toContain("need Finance access");expect(node.textContent).not.toContain("INV-42");
});
