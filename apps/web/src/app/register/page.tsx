import { headers } from "next/headers";
import { AuthForm } from "@/components/AuthForm";
import { signupCountry } from "./country";

export default async function RegisterPage() {
  const country = await signupCountry(await headers());
  return <AuthForm mode="register" initialCountry={country} />;
}
