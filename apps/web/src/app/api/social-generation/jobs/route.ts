import { POST as forward } from "../../[...path]/route";

export async function POST(request: Request): Promise<Response> {
  // Older Social tabs cannot bind their draft to the account that composed it.
  if (!request.headers.get("X-Taslim-Expected-User")?.trim()) {
    return Response.json(
      { error: { code: "SOCIAL_CLIENT_REFRESH_REQUIRED", message: "Reload Social Studio and review your draft before submitting it." } },
      { status: 409, headers: { "Cache-Control": "no-store" } },
    );
  }

  return forward(request, { params: Promise.resolve({ path: ["social-generation", "jobs"] }) });
}
