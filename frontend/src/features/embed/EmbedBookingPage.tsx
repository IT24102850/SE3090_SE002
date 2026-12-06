import { API_BASE_URL } from '../../api/apiBaseUrl';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import axios from 'axios';
import { useParams, useSearchParams } from 'react-router-dom';
import { collectAttribution } from './attribution';
import './embed.css';

/* The booking widget a business embeds on its own website.
 *
 * Rendered inside an iframe that public/embed.js mounts on the host page, so
 * it has no Unify chrome, no auth, and no dependency on the host's CSS. It
 * talks only to the anonymous /api/public/booking endpoints; everything it
 * shows (prices, sailings, seats left) comes from there, and the server
 * re-prices and re-checks capacity on submission, so nothing the visitor can
 * change in the DOM changes what gets booked.
 *
 * Two shapes of business, decided by what the catalog returns:
 *   - departures  -> pick a date, then a sailing on that date (whale
 *                    watching, safaris, boat trips)
 *   - no departures -> pick a resource and a day, then a free slot
 *
 * Host-page contract (window.postMessage to the parent):
 *   { type: 'unify-booking:height', height }     whenever our height changes
 *   { type: 'unify-booking:booked', reference }  after a successful booking
 */


interface Catalog {
  tenant: { id: string; name: string; logoUrl: string | null; website: string | null; businessType: string; subType: string | null; contactPhone: string | null };
  bookingTypes: BookingType[];
  departures: Departure[];
  resources: { id: string; name: string; category: string; description: string | null }[];
}
interface BookingType {
  id: string; name: string; description: string | null; defaultDurationMinutes: number; requiresApproval: boolean;
  category?: string | null;
  currency: string; pricing: { adult: number | null; child: number | null; infant: number | null };
}

/* Add-ons (hotel pickup and the like) are extras, not something to book on
 * their own, so they stay out of the tour list. */
const isTour = (bt: BookingType) => (bt.category ?? '').trim().toLowerCase() !== 'addon';

/* data-service matching: the id, or the name ignoring case, punctuation and a
 * trailing plural "s", so a site's "Coastal Boat Tour" finds "Coastal Boat Tours". */
const serviceKey = (v: string) => v.toLowerCase().replace(/[^a-z0-9]/g, '').replace(/s$/, '');
export const matchService = (types: BookingType[], wanted: string): BookingType | undefined => {
  const w = wanted.trim().toLowerCase();
  if (!w) return undefined;
  return types.find((bt) => bt.id.toLowerCase() === w)
    ?? types.find((bt) => bt.name.trim().toLowerCase() === w)
    ?? types.find((bt) => serviceKey(bt.name) === serviceKey(w));
};
interface Departure {
  id: string; resourceId: string; vesselName: string; bookingTypeId: string | null; bookingTypeName: string | null;
  scheduledDeparture: string; scheduledReturn: string; capacity: number; seatsRemaining: number | null;
}
interface Slot { startTime: string; endTime: string; isAvailable: boolean }
interface Confirmation {
  id: string; reference: string; status: string; startTime: string; endTime: string; resourceName: string;
  tickets: { type: string; qty: number; unitPrice: number; lineTotal: number }[]; total: number; currency: string; seasonLabel: string | null;
}

/* Times are the business's wall clock, not the visitor's. A tourist planning
 * from Berlin needs to see the 06:00 sailing as 06:00, the time they have to
 * be at the harbour. data-timezone on the snippet overrides the default. */
export const DEFAULT_TIME_ZONE = 'Asia/Colombo';
export const resolveTimeZone = (tz: string | null | undefined) => {
  if (!tz) return DEFAULT_TIME_ZONE;
  try { new Intl.DateTimeFormat('en-US', { timeZone: tz }); return tz; } catch { return DEFAULT_TIME_ZONE; }
};
const zoned = (d: Date, timeZone: string) => {
  const parts = Object.fromEntries(new Intl.DateTimeFormat('en-US', {
    timeZone, hourCycle: 'h23', year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit',
  }).formatToParts(d).map((p) => [p.type, p.value]));
  return { y: +parts.year, m: +parts.month, d: +parts.day, h: +parts.hour % 24, min: +parts.minute };
};
const dayKeyIn = (iso: string, timeZone: string) => {
  const z = zoned(new Date(iso), timeZone);
  return `${z.y}-${String(z.m).padStart(2, '0')}-${String(z.d).padStart(2, '0')}`;
};
/* Minutes east of UTC in `timeZone` on the day `key` (YYYY-MM-DD): what the
 * slot endpoint needs to read the weekly schedule as local time. */
export const utcOffsetMinutes = (timeZone: string, key: string) => {
  const at = new Date(`${key}T12:00:00Z`);
  const z = zoned(at, timeZone);
  return Math.round((Date.UTC(z.y, z.m - 1, z.d, z.h, z.min) - at.getTime()) / 60000);
};
const fmtDay = (key: string) =>
  new Date(`${key}T12:00:00`).toLocaleDateString(undefined, { weekday: 'short', day: 'numeric', month: 'short', year: 'numeric' });
const fmtTimeIn = (iso: string, timeZone: string) =>
  new Date(iso).toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit', timeZone });
const fmtMoney = (n: number, currency: string) =>
  `${currency} ${n.toLocaleString(undefined, { minimumFractionDigits: 0, maximumFractionDigits: 2 })}`;

const post = (msg: Record<string, unknown>) => {
  if (window.parent !== window) window.parent.postMessage({ source: 'unify-booking', ...msg }, '*');
};

export default function EmbedBookingPage() {
  const { tenantId = '' } = useParams();
  const [params] = useSearchParams();
  const accent = params.get('accent');
  const theme = params.get('theme') === 'dark' ? 'dark' : 'light';
  const whatsappParam = params.get('whatsapp');
  /* data-service on the snippet: the tour this page sells (a booking type id
   * or name), so a whale-watching page opens on whale watching. */
  const serviceParam = (params.get('service') ?? '').trim().toLowerCase();
  const timeZone = resolveTimeZone(params.get('tz'));
  const dayKey = useCallback((iso: string) => dayKeyIn(iso, timeZone), [timeZone]);
  const fmtTime = (iso: string) => fmtTimeIn(iso, timeZone);
  const todayKey = () => dayKey(new Date().toISOString());

  const [catalog, setCatalog] = useState<Catalog | null>(null);
  const [loadError, setLoadError] = useState('');

  const [fullName, setFullName] = useState('');
  const [email, setEmail] = useState('');
  const [phone, setPhone] = useState('');
  const [date, setDate] = useState('');
  const [departureId, setDepartureId] = useState('');
  const [resourceId, setResourceId] = useState('');
  const [serviceId, setServiceId] = useState('');
  const [slotStart, setSlotStart] = useState('');
  const [slots, setSlots] = useState<Slot[] | null>(null);
  const [adults, setAdults] = useState(2);
  const [children, setChildren] = useState(0);
  const [infants, setInfants] = useState(0);
  const [notes, setNotes] = useState('');
  const [honeypot, setHoneypot] = useState('');

  const [stage, setStage] = useState<'form' | 'review' | 'done'>('form');
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState('');
  const [confirmation, setConfirmation] = useState<Confirmation | null>(null);

  const rootRef = useRef<HTMLDivElement>(null);

  /* Captured once, on arrival: UTM tags, click ids and the inbox thread id
   * that tell the business which post, ad or DM produced this booking. */
  const attribution = useMemo(
    () => collectAttribution(window.location.href, document.referrer, window.parent !== window),
    [],
  );

  /* Keep the host page's iframe the same height as our content. */
  useEffect(() => {
    const el = rootRef.current;
    if (!el || typeof ResizeObserver === 'undefined') return;
    const ro = new ResizeObserver(() => post({ type: 'unify-booking:height', height: Math.ceil(el.getBoundingClientRect().height) }));
    ro.observe(el);
    return () => ro.disconnect();
  }, []);

  useEffect(() => {
    if (accent && /^#?[0-9a-f]{3,8}$/i.test(accent)) {
      document.documentElement.style.setProperty('--ub-accent', accent.startsWith('#') ? accent : `#${accent}`);
    }
    document.documentElement.dataset.ubTheme = theme;
  }, [accent, theme]);

  useEffect(() => {
    let cancelled = false;
    axios.get<Catalog>(`${API_BASE_URL}/public/booking/${tenantId}/catalog`)
      .then((r) => {
        if (cancelled) return;
        setCatalog(r.data);
        const tourTypes = r.data.bookingTypes.filter(isTour);
        const wanted = serviceParam
          ? matchService(tourTypes, serviceParam)
          : undefined;
        // One type: nothing to choose. Otherwise the visitor picks, unless the page named one.
        setServiceId(wanted?.id ?? (tourTypes.length === 1 ? tourTypes[0].id : ''));
        // One boat / room / practitioner: nothing to choose, so it is shown, not asked.
        if (r.data.resources.length === 1) setResourceId(r.data.resources[0].id);
      })
      .catch((err) => {
        if (cancelled) return;
        setLoadError(axios.isAxiosError(err) && err.response?.status === 404
          ? 'This booking form is not linked to a business yet.'
          : 'The booking service is unavailable right now. Please try again shortly.');
      });
    return () => { cancelled = true; };
  }, [tenantId, serviceParam]);

  const hasDepartures = (catalog?.departures.length ?? 0) > 0;
  const tours = useMemo(() => (catalog?.bookingTypes ?? []).filter(isTour), [catalog]);

  /* Departure mode: the dates that have at least one open sailing. */
  const departureDays = useMemo(() => {
    const map = new Map<string, Departure[]>();
    for (const d of catalog?.departures ?? []) {
      const k = dayKey(d.scheduledDeparture);
      map.set(k, [...(map.get(k) ?? []), d]);
    }
    return map;
  }, [catalog, dayKey]);
  const departuresOnDay = date ? departureDays.get(date) ?? [] : [];
  const departure = catalog?.departures.find((d) => d.id === departureId) ?? null;

  /* Slot mode: fetch free slots when resource + date are chosen. */
  useEffect(() => {
    if (hasDepartures || !resourceId || !date) { setSlots(null); return; }
    let cancelled = false;
    setSlots(null);
    axios.get(`${API_BASE_URL}/bookings/available-slots`, {
      params: { resourceId, date, bookingTypeId: serviceId || undefined, tz: utcOffsetMinutes(timeZone, date) },
    }).then((r) => { if (!cancelled) setSlots(r.data.slots ?? []); })
      .catch(() => { if (!cancelled) setSlots([]); });
    return () => { cancelled = true; };
  }, [hasDepartures, resourceId, date, serviceId, timeZone]);

  /* A day with exactly one open time (Mirissa's single morning sailing) has
   * nothing to pick either: take it, and show it as information. */
  const openSlots = useMemo(() => (slots ?? []).filter((s) => s.isAvailable), [slots]);
  const onlySlot = openSlots.length === 1 ? openSlots[0] : null;
  useEffect(() => {
    if (onlySlot) setSlotStart(onlySlot.startTime);
  }, [onlySlot]);

  /* The type that prices the form. Once a sailing is chosen it is that
   * sailing's type. Before that, the type the upcoming sailings actually
   * run on - not the alphabetically first type the business offers, which
   * for a whale-watching operator that also lists "Coastal Boat Tours"
   * would show the wrong prices until the visitor picked a date. */
  const bookingType: BookingType | null = useMemo(() => {
    if (!catalog) return null;
    const byId = (id: string | null | undefined) => (id ? catalog.bookingTypes.find((bt) => bt.id === id) ?? null : null);
    if (departure) return byId(departure.bookingTypeId) ?? catalog.bookingTypes[0] ?? null;
    /* No sailings scheduled: the visitor's chosen tour prices the form.
     * Falling back to the first type here priced a whale-watching booking
     * as a "Coastal Boat Tour" and recorded it as one. */
    if (catalog.departures.length === 0) return byId(serviceId);
    const counts = new Map<string, number>();
    for (const d of catalog.departures) if (d.bookingTypeId) counts.set(d.bookingTypeId, (counts.get(d.bookingTypeId) ?? 0) + 1);
    const commonest = [...counts.entries()].sort((a, b) => b[1] - a[1])[0]?.[0];
    return byId(commonest) ?? catalog.bookingTypes[0] ?? null;
  }, [catalog, departure, serviceId]);

  const currency = bookingType?.currency ?? 'LKR';
  const price = (t: 'adult' | 'child' | 'infant') => bookingType?.pricing[t] ?? 0;
  const infantsPriced = bookingType?.pricing.infant != null;
  const seats = adults + children + infants;
  const seatsLeft = departure?.seatsRemaining ?? null;
  const estimate = adults * price('adult') + children * price('child') + infants * price('infant');

  const when = departure
    ? `${fmtDay(dayKey(departure.scheduledDeparture))} · ${fmtTime(departure.scheduledDeparture)}`
    : slotStart ? `${fmtDay(date)} · ${fmtTime(slotStart)}` : '';
  const where = departure?.vesselName ?? catalog?.resources.find((r) => r.id === resourceId)?.name ?? '';

  /* WhatsApp, alongside Unify - not instead of it.
   *
   * Many small operators ran their bookings off a "send via WhatsApp" form
   * before Unify, and the team on the boat still reads that chat. So when a
   * number is known (the snippet's data-whatsapp, else the business's
   * contact phone in Unify) confirming a booking also opens WhatsApp with
   * the same message such a form would have sent, plus the Unify reference
   * so the two can be matched up. The record lives in Unify either way. */
  const whatsappNumber = (whatsappParam ?? catalog?.tenant.contactPhone ?? '').replace(/[^0-9]/g, '');
  const whatsappUrl = (c: Confirmation | null) => {
    if (!whatsappNumber) return '';
    const lines = [
      `New Booking from ${catalog?.tenant.name ?? 'website'}` + (c ? ` (ref ${c.reference})` : ''),
      '',
      `Name: ${fullName.trim()}`,
      `Email: ${email.trim()}`,
      `Phone: ${phone.trim()}`,
      `Date: ${c ? fmtDay(dayKey(c.startTime)) : departure ? fmtDay(dayKey(departure.scheduledDeparture)) : fmtDay(date)}`,
      `Time: ${c ? fmtTime(c.startTime) : departure ? fmtTime(departure.scheduledDeparture) : fmtTime(slotStart)}`,
      `Where: ${c?.resourceName ?? where}`,
      ...(c
        ? c.tickets.map((t) => `${t.type} Tickets: ${t.qty} × ${fmtMoney(t.unitPrice, c.currency)}`)
        : [
          `Adult Tickets: ${adults} × ${fmtMoney(price('adult'), currency)}`,
          ...(children > 0 ? [`Child Tickets: ${children} × ${fmtMoney(price('child'), currency)}`] : []),
          ...(infantsPriced && infants > 0 ? [`Infant Tickets: ${infants} × ${fmtMoney(price('infant'), currency)}`] : []),
        ]),
      `Total: ${c ? fmtMoney(c.total, c.currency) : fmtMoney(estimate, currency)}`,
      `Special Requests: ${notes.trim() || 'None'}`,
    ];
    return `https://wa.me/${whatsappNumber}?text=${encodeURIComponent(lines.join('\n'))}`;
  };

  const validate = () => {
    if (!fullName.trim()) return 'Please enter your full name.';
    if (!/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email.trim())) return 'Please enter a valid email address.';
    if (phone.trim().length < 6) return 'Please enter a phone number we can reach you on.';
    if (!hasDepartures && !bookingType) return 'Please choose a tour.';
    if (hasDepartures ? !departureId : !(resourceId && slotStart)) return hasDepartures ? 'Please choose a departure.' : 'Please choose a time.';
    if (adults < 1) return 'At least one adult is required.';
    if (seatsLeft != null && seats > seatsLeft) return `Only ${seatsLeft} seat${seatsLeft === 1 ? '' : 's'} left on that departure.`;
    return '';
  };

  const review = (e: React.FormEvent) => {
    e.preventDefault();
    const v = validate();
    setError(v);
    if (!v) setStage('review');
  };

  const submit = async (viaWhatsapp: boolean) => {
    setSubmitting(true);
    setError('');
    // Popup blockers only allow a window opened inside the click itself, so
    // open it now and give it the WhatsApp URL once the booking exists.
    const chat = viaWhatsapp && whatsappNumber ? window.open('', '_blank') : null;
    try {
      const { data } = await axios.post<Confirmation>(`${API_BASE_URL}/public/booking/${tenantId}`, {
        fullName: fullName.trim(), email: email.trim(), phone: phone.trim(),
        departureId: hasDepartures ? departureId : null,
        resourceId: hasDepartures ? null : resourceId,
        bookingTypeId: hasDepartures ? null : bookingType?.id ?? null,
        startTime: hasDepartures ? null : slotStart,
        adults, children, infants: infantsPriced ? infants : 0,
        notes: notes.trim() || null,
        pageUrl: attribution.landingUrl ?? (document.referrer || null),
        website: honeypot,
        attribution,
      });
      setConfirmation(data);
      setStage('done');
      post({ type: 'unify-booking:booked', reference: data.reference });
      if (chat) chat.location.href = whatsappUrl(data);
    } catch (err) {
      chat?.close();
      const message = axios.isAxiosError(err) ? err.response?.data?.message : undefined;
      setError(message || 'We could not place the booking. Please try again or contact us directly.');
      setStage('form');
    } finally {
      setSubmitting(false);
    }
  };

  const reset = useCallback(() => {
    setStage('form'); setConfirmation(null); setDepartureId(''); setSlotStart(''); setNotes(''); setError('');
  }, []);

  /* ── Render ─────────────────────────────────────────────────────── */

  if (loadError) return <div className="ub" ref={rootRef}><div className="ub-card ub-notice">{loadError}</div></div>;
  if (!catalog) return <div className="ub" ref={rootRef}><div className="ub-card ub-notice"><span className="ub-spinner" /> Loading…</div></div>;

  const brand = (
    <header className="ub-head">
      {catalog.tenant.logoUrl && <img className="ub-logo" src={catalog.tenant.logoUrl} alt="" />}
      <div>
        <div className="ub-kicker">Book with {catalog.tenant.name}</div>
        <h2 className="ub-title">{stage === 'done' ? 'Request received' : stage === 'review' ? 'Review your booking' : 'Reserve your seats'}</h2>
      </div>
    </header>
  );

  if (stage === 'done' && confirmation) {
    return (
      <div className="ub" ref={rootRef}>
        <div className="ub-card">
          {brand}
          <div className="ub-done">
            <div className="ub-done-mark">✓</div>
            <p className="ub-done-lead">Thanks, {fullName.split(' ')[0]}. Your booking request is with the team.</p>
            <p className="ub-done-ref">Reference <b>{confirmation.reference}</b></p>
            <dl className="ub-summary">
              <dt>Where</dt><dd>{confirmation.resourceName}</dd>
              <dt>When</dt><dd>{fmtDay(dayKey(confirmation.startTime))} · {fmtTime(confirmation.startTime)}</dd>
              <dt>Tickets</dt><dd>{confirmation.tickets.map((t) => `${t.qty} × ${t.type}`).join(', ')}</dd>
              <dt>Total</dt><dd><b>{fmtMoney(confirmation.total, confirmation.currency)}</b>{confirmation.seasonLabel ? <small> · {confirmation.seasonLabel}</small> : null}</dd>
            </dl>
            <p className="ub-muted">We'll confirm by email or phone at <b>{email}</b> / <b>{phone}</b>. Nothing is charged until the team confirms.</p>
            <div className="ub-actions ub-actions-center">
              {whatsappNumber && (
                <a className="ub-btn ub-btn-whatsapp" href={whatsappUrl(confirmation)} target="_blank" rel="noreferrer">
                  <WhatsAppIcon /> Send details on WhatsApp
                </a>
              )}
              <button type="button" className="ub-btn ub-btn-ghost" onClick={reset}>Make another booking</button>
            </div>
          </div>
        </div>
        <Footer />
      </div>
    );
  }

  if (stage === 'review') {
    return (
      <div className="ub" ref={rootRef}>
        <div className="ub-card">
          {brand}
          {error && <div className="ub-error" role="alert">{error}</div>}
          <dl className="ub-summary">
            <dt>Name</dt><dd>{fullName}</dd>
            <dt>Contact</dt><dd>{email}<br />{phone}</dd>
            <dt>Where</dt><dd>{where}</dd>
            <dt>When</dt><dd>{when}</dd>
            <dt>Tickets</dt>
            <dd>
              {adults} × Adult ({fmtMoney(price('adult'), currency)})
              {children > 0 && <><br />{children} × Child ({fmtMoney(price('child'), currency)})</>}
              {infantsPriced && infants > 0 && <><br />{infants} × Infant ({fmtMoney(price('infant'), currency)})</>}
            </dd>
            {notes && <><dt>Requests</dt><dd>{notes}</dd></>}
            <dt>Estimated total</dt><dd className="ub-total">{fmtMoney(estimate, currency)}</dd>
          </dl>
          <p className="ub-muted">Seasonal rates may apply for your date; the confirmed total is shown after booking.</p>
          <div className="ub-actions">
            <button type="button" className="ub-btn ub-btn-ghost" onClick={() => setStage('form')} disabled={submitting}>Edit</button>
            {whatsappNumber ? (
              <>
                <button type="button" className="ub-btn ub-btn-ghost" onClick={() => submit(false)} disabled={submitting}>Confirm only</button>
                <button type="button" className="ub-btn ub-btn-primary" onClick={() => submit(true)} disabled={submitting}>
                  {submitting ? <><span className="ub-spinner" /> Booking…</> : <><WhatsAppIcon /> Confirm &amp; send on WhatsApp</>}
                </button>
              </>
            ) : (
              <button type="button" className="ub-btn ub-btn-primary" onClick={() => submit(false)} disabled={submitting}>
                {submitting ? <><span className="ub-spinner" /> Booking…</> : 'Confirm booking'}
              </button>
            )}
          </div>
          {whatsappNumber && <p className="ub-muted ub-center">Both send the booking to the team; WhatsApp also opens a chat with the details pre-filled.</p>}
        </div>
        <Footer />
      </div>
    );
  }

  return (
    <div className="ub" ref={rootRef}>
      <form className="ub-card" onSubmit={review} noValidate>
        {brand}
        {error && <div className="ub-error" role="alert">{error}</div>}

        <div className="ub-grid">
          <label className="ub-field ub-full">
            <span>Full name</span>
            <input value={fullName} onChange={(e) => setFullName(e.target.value)} autoComplete="name" placeholder="Your full name" required />
          </label>
          <label className="ub-field">
            <span>Email address</span>
            <input type="email" value={email} onChange={(e) => setEmail(e.target.value)} autoComplete="email" placeholder="you@example.com" required />
          </label>
          <label className="ub-field">
            <span>Phone / WhatsApp</span>
            <input type="tel" value={phone} onChange={(e) => setPhone(e.target.value)} autoComplete="tel" placeholder="+94 77 000 0000" required />
          </label>

          {hasDepartures ? (
            <>
              <label className="ub-field">
                <span>Tour date</span>
                <select value={date} onChange={(e) => { setDate(e.target.value); setDepartureId(''); }} required>
                  <option value="">Choose a date</option>
                  {[...departureDays.keys()].map((k) => <option key={k} value={k}>{fmtDay(k)}</option>)}
                </select>
              </label>
              <label className="ub-field">
                <span>Departure</span>
                <select value={departureId} onChange={(e) => setDepartureId(e.target.value)} disabled={!date} required>
                  <option value="">{date ? 'Choose a departure' : 'Pick a date first'}</option>
                  {departuresOnDay.map((d) => {
                    const full = d.seatsRemaining != null && d.seatsRemaining <= 0;
                    return (
                      <option key={d.id} value={d.id} disabled={full}>
                        {fmtTime(d.scheduledDeparture)} · {d.vesselName}
                        {d.seatsRemaining != null ? (full ? ' · Full' : ` · ${d.seatsRemaining} seats left`) : ''}
                      </option>
                    );
                  })}
                </select>
              </label>
            </>
          ) : (
            <>
              {tours.length > 1 && (
                <label className="ub-field ub-full">
                  <span>Tour</span>
                  <select value={serviceId} onChange={(e) => { setServiceId(e.target.value); setSlotStart(''); }} required>
                    <option value="">Choose a tour</option>
                    {tours.map((bt) => (
                      <option key={bt.id} value={bt.id}>
                        {bt.name}{bt.pricing.adult ? ` · ${fmtMoney(bt.pricing.adult, bt.currency)} per adult` : ''}
                      </option>
                    ))}
                  </select>
                </label>
              )}
              {catalog.resources.length === 1 ? (
                <div className="ub-field ub-full">
                  <span>{catalog.tenant.businessType === 'Tourism' ? 'Departure' : 'Service'}</span>
                  <div className="ub-static" data-testid="ub-resource">
                    {catalog.resources[0].name}
                    {catalog.resources[0].description && <small>{catalog.resources[0].description}</small>}
                  </div>
                </div>
              ) : (
                <label className="ub-field">
                  <span>Choose</span>
                  <select value={resourceId} onChange={(e) => { setResourceId(e.target.value); setSlotStart(''); }} required>
                    <option value="">Select…</option>
                    {catalog.resources.map((r) => <option key={r.id} value={r.id}>{r.name}</option>)}
                  </select>
                </label>
              )}
              <label className="ub-field">
                <span>Date</span>
                <input type="date" min={todayKey()} value={date} onChange={(e) => { setDate(e.target.value); setSlotStart(''); }} required />
              </label>
              {openSlots.length > 1 ? (
                <label className={catalog.resources.length === 1 ? 'ub-field' : 'ub-field ub-full'}>
                  <span>Time</span>
                  <select value={slotStart} onChange={(e) => setSlotStart(e.target.value)} required>
                    <option value="">Choose a time</option>
                    {openSlots.map((s) => (
                      <option key={s.startTime} value={s.startTime}>{fmtTime(s.startTime)} – {fmtTime(s.endTime)}</option>
                    ))}
                  </select>
                </label>
              ) : (
                <div className={catalog.resources.length === 1 ? 'ub-field' : 'ub-field ub-full'}>
                  <span>Time</span>
                  <div className={onlySlot ? 'ub-static' : 'ub-static ub-static-muted'} data-testid="ub-time" aria-live="polite">
                    {onlySlot ? fmtTime(onlySlot.startTime)
                      : !resourceId || !date ? (catalog.resources.length === 1 ? 'Pick a date' : 'Choose a boat and date first')
                      : slots === null ? 'Checking availability…'
                      : 'No times available that day'}
                  </div>
                </div>
              )}
            </>
          )}

          <Counter label="Adults" hint={price('adult') ? `${fmtMoney(price('adult'), currency)} each` : '12+'} value={adults} min={1} onChange={setAdults} />
          <Counter label="Children" hint={price('child') ? `${fmtMoney(price('child'), currency)} each` : 'under 12'} value={children} min={0} onChange={setChildren} />
          {infantsPriced && (
            <Counter label="Infants" hint={price('infant') ? `${fmtMoney(price('infant'), currency)} each` : 'free'} value={infants} min={0} onChange={setInfants} />
          )}

          <label className="ub-field ub-full">
            <span>Special requests <em>(optional)</em></span>
            <textarea value={notes} onChange={(e) => setNotes(e.target.value)} rows={3} placeholder="Dietary needs, mobility, pick-up, a birthday…" maxLength={2000} />
          </label>

          {/* Honeypot - invisible to people, tempting to bots. */}
          <label className="ub-hp" aria-hidden="true">
            Website <input tabIndex={-1} autoComplete="off" value={honeypot} onChange={(e) => setHoneypot(e.target.value)} />
          </label>
        </div>

        <div className="ub-bar">
          <div>
            <div className="ub-bar-label">Estimated total</div>
            <div className="ub-bar-total">{fmtMoney(estimate, currency)}</div>
            <div className="ub-muted">{seats} seat{seats === 1 ? '' : 's'}{seatsLeft != null ? ` · ${seatsLeft} left` : ''}</div>
          </div>
          <button type="submit" className="ub-btn ub-btn-primary">Preview booking</button>
        </div>
      </form>
      <Footer />
    </div>
  );
}

function Counter({ label, hint, value, min, onChange }: { label: string; hint: string; value: number; min: number; onChange: (n: number) => void }) {
  return (
    <div className="ub-field">
      <span>{label} <em>{hint}</em></span>
      <div className="ub-counter">
        <button type="button" onClick={() => onChange(Math.max(min, value - 1))} aria-label={`Fewer ${label.toLowerCase()}`} disabled={value <= min}>−</button>
        <output>{value}</output>
        <button type="button" onClick={() => onChange(Math.min(20, value + 1))} aria-label={`More ${label.toLowerCase()}`}>+</button>
      </div>
    </div>
  );
}

function WhatsAppIcon() {
  return (
    <svg width="17" height="17" viewBox="0 0 24 24" fill="currentColor" aria-hidden="true">
      <path d="M12 2a10 10 0 0 0-8.6 15.1L2 22l5-1.3A10 10 0 1 0 12 2Zm0 18.2a8.2 8.2 0 0 1-4.2-1.2l-.3-.2-3 .8.8-2.9-.2-.3A8.2 8.2 0 1 1 12 20.2Zm4.5-6.1c-.2-.1-1.5-.7-1.7-.8s-.4-.1-.6.1-.6.8-.8 1-.3.2-.5.1a6.7 6.7 0 0 1-3.3-2.9c-.3-.4.3-.4.7-1.3.1-.2 0-.3 0-.4l-.8-1.8c-.2-.5-.4-.4-.6-.4h-.5a1 1 0 0 0-.7.3 3 3 0 0 0-.9 2.2 5.2 5.2 0 0 0 1.1 2.7 11.8 11.8 0 0 0 4.5 4c1.7.7 2 .6 2.7.5a2.3 2.3 0 0 0 1.5-1.1 1.9 1.9 0 0 0 .1-1.1c0-.1-.2-.2-.5-.3Z" />
    </svg>
  );
}

function Footer() {
  return <p className="ub-foot">Secure booking powered by <b>Unify</b></p>;
}
