// The invented company data of live-usage.mjs (the usage history of the Analytics pictures). No imports: checked by scripts/tests without a host.
export const USAGE_TENANT = { id: 'northwind-outfitters', name: 'Northwind Outfitters' };
const MAIL = 'northwind.example.test';
/** Four colleagues besides the administrator; each holds a built-in access profile. */
export const USAGE_PEOPLE = [
  { userName: 'nora.whitfield', displayName: 'Nora Whitfield', profile: 'operator' },
  { userName: 'tobias.klein', displayName: 'Tobias Klein', profile: 'developer' },
  { userName: 'amara.okafor', displayName: 'Amara Okafor', profile: 'operator' },
  { userName: 'julian.reyes', displayName: 'Julian Reyes', profile: 'developer' },
].map((p) => ({ ...p, email: `${p.userName}@${MAIL}` }));
export const USAGE_AGENTS = {
  support: { name: 'Support Assistant', provider: 'anthropic', model: 'claude-haiku-5-5', description: 'Drafts replies to customer questions about orders, returns and delivery.', systemPrompt: 'You are the support assistant of Northwind Outfitters, an outdoor clothing and equipment retailer. Answer in at most four short sentences, in a friendly and precise tone.' },
  contracts: { name: 'Contracts Reviewer', provider: 'anthropic', model: 'claude-haiku-5-5', description: 'Reads supplier contract clauses and points out the risks.', systemPrompt: 'You review clauses of supplier contracts for Northwind Outfitters. Name the risk in one sentence, then suggest a safer wording in one sentence. You are not a lawyer; say so once at the end.' },
  billing: { name: 'Billing FAQ', provider: 'anthropic', model: 'claude-haiku-5-5', description: 'Answers questions about invoices, payment terms and refunds.', systemPrompt: 'You answer billing questions for Northwind Outfitters: invoices are due 30 days after delivery, card refunds take 5 to 7 business days, and credit notes are issued for returned goods. Answer in at most three sentences.' },
  docs: { name: 'Product Docs', provider: 'google-gemini', model: 'gemini-3.5-flash-lite', collection: 'Product Docs', description: 'Answers product and care questions from the Northwind product guides.', systemPrompt: 'You answer questions about Northwind Outfitters products. Search the knowledge base first and answer only from what it returns, in at most four sentences. Say when the guides do not cover the question.' },
};
export const USAGE_DOCS = [
  { file: 'waterproof-jackets.md', title: 'Waterproof jackets: care and re-proofing', content: '# Waterproof jackets\n\nWash a Northwind shell jacket at 30 degrees with a technical detergent, never with fabric softener. Tumble dry on low heat for 20 minutes to reactivate the water-repellent finish. Re-proof the jacket with a spray-on treatment once water stops beading on the surface, usually after 30 to 40 washes.\n\nThe Ridge 3-layer jacket is rated 20,000 mm; the Trail 2.5-layer jacket is rated 10,000 mm.\n' },
  { file: 'hiking-boots.md', title: 'Hiking boots: sizing and break-in', content: '# Hiking boots\n\nNorthwind boots run half a size small. Order half a size up if you wear thick wool socks. Break the boots in with two or three short walks of an hour before a long hike. Leather boots need a wax treatment every three months; synthetic boots only need rinsing and air drying away from heat.\n' },
  { file: 'returns-policy.md', title: 'Returns and exchanges', content: '# Returns policy\n\nUnworn items can be returned within 60 days of delivery with the original tags. Return shipping is free inside the EU and Switzerland. Worn boots and jackets with visible wear are not accepted, except when a defect is documented. Exchanges for another size are shipped the day the return scans at our warehouse.\n' },
  { file: 'sleeping-bags.md', title: 'Sleeping bags: temperature ratings', content: '# Sleeping bags\n\nEvery bag lists a comfort and a limit rating. The Alpine 0 bag has a comfort rating of 2 degrees Celsius and a limit of -4. Store bags loose in the cotton sack, never compressed, and wash them once a season in a front-loading machine with down detergent.\n' },
  { file: 'backpack-fitting.md', title: 'Backpacks: fitting guide', content: '# Backpack fitting\n\nMeasure your torso from the C7 vertebra to the top of your hip bones. 40 to 46 cm needs size S, 46 to 52 cm size M, over 52 cm size L. The hip belt carries 80 percent of the load: it should sit on the hip bones, not on the waist.\n' },
];
const Q = (agent, ...texts) => texts.map((text) => ({ agent, text }));
export const USAGE_QUESTIONS = [
  ...Q('support',
    'A customer says her order of two jackets arrived with one missing. How should I answer?',
    'Write a short reply to a customer who wants to return worn hiking boots after 70 days.',
    'A customer asks when his parcel will arrive if it left the warehouse on Tuesday. We ship with a courier in 2 to 3 days.',
    'Draft an apology for a delayed delivery of a sleeping bag, offering free express shipping on the next order.',
    'How do I tell a customer politely that a size exchange takes about a week?',
    'A customer asks if we ship to Norway. What do I say?',
    'Reply to a customer who wants to know if the Trail jacket is warm enough for -5 degrees.',
    'Write a thank-you message to a customer who left a five star review of the Alpine 0 bag.',
    'A customer was charged twice for one order. What should I tell her first?',
    'Suggest three subject lines for the newsletter announcing the spring catalogue.',
    'A customer asks for a gift receipt. How do I explain what we can do?',
    'Summarise in two sentences why a customer might be unhappy about a 9 day delivery.'),
  ...Q('contracts',
    'Clause: "The supplier may change prices with 7 days notice." What is the risk?',
    'Clause: "Liability of the supplier is limited to the value of the delayed shipment." Is that acceptable for a seasonal order?',
    'Clause: "This agreement renews automatically for 24 months unless cancelled 90 days before the end." What should I check?',
    'Clause: "Goods are delivered ex works." What does that mean for our insurance?',
    'Clause: "Either party may terminate with immediate effect for any breach." Suggest a safer wording.',
    'Clause: "Payment is due 10 days after the invoice date, not after delivery." Is that a problem?',
    'Clause: "The supplier may subcontract production without informing us." What are the risks?',
    'Clause: "Quality complaints must be raised within 48 hours of delivery." Is that realistic for 500 jackets?'),
  ...Q('billing',
    'When is an invoice due and how do I read the due date on it?',
    'How long does a card refund take after a return is received?',
    'A customer paid by bank transfer and wants a refund. What are the steps?',
    'What is a credit note and when do we issue one?',
    'Can a company customer get an invoice with a different billing address after the order?',
    'A customer says the VAT on his invoice is wrong. What do I ask him for?',
    'What happens if an invoice is paid 10 days late?',
    'Explain to a customer why her refund is less than the price she paid (shipping was not refunded).'),
  ...Q('docs',
    'How often should I wash a waterproof jacket and which detergent do I use?',
    'My boots feel tight. Which size should I order and how do I break them in?',
    'What is the temperature rating of the Alpine 0 sleeping bag?',
    'How do I choose the right backpack size?',
    'Can I return boots I wore on one hike?',
    'How should I store my sleeping bag between trips?',
    'How do I know when to re-proof a jacket?',
    'What is the waterproof rating of the Ridge jacket?'),
];
