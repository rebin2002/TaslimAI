import { RetailHome } from "@/components/retail/RetailHome";

export const metadata = {
  title: "Taslim.ai | Product ads and Movie Studio",
  robots: {index:false, follow:false},
  alternates: {canonical:"https://taslim.ai/discover"},
  openGraph: {title:"Taslim.ai | Product ads and Movie Studio", url:"https://taslim.ai/discover", type:"website"},
  description:
    "Explore product campaigns, prepare a multilingual poster and plan a video in Taslim.ai.",
};

export default function DiscoverPage() {
  return <RetailHome />;
}
