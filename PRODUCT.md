# WinCalendar

<!-- impeccable:product-schema 1 -->

## Platform

Native Windows desktop; Windows 11.

## Stack

C# 5, the Windows .NET Framework desktop runtime, Windows Forms as the background host, Win32 shell integration. No third-party packages or SDK installation.

## Users and purpose

The user wants to see today's weekday and day number continuously in the taskbar, like the date on the macOS Dock calendar icon. It should sit first among left-aligned application icons. Clicking the icon now opens a small local month calendar with a button to Google Calendar.

## Capabilities and constraints

- Current local day number and a two-letter Russian weekday directly on the application icon.
- Clicking or explicitly launching the application toggles a compact month calendar near the pointer. Background startup stays invisible.
- Once pinned, hide the running-app button; retain only the pinned date icon and background updater.
- Fill the existing icon slot with larger weekday and day glyphs; do not change global Windows scale settings.
- Keep a minimized native host alive for the taskbar button and automatic date updates.
- The user pins and reorders the application using Windows itself.
- Calendar supports month navigation, Monday-first weeks, today and selected-day highlights, and a Today button. Selection does not change the taskbar date.
- A button in the panel opens Google Calendar in the default browser. Optional Google authorization reads the primary and additional readable calendars of one account; hidden/deleted and free-busy-only entries are skipped. Date dots and a selected-day list expose meetings, their source calendar and browser links. Browser display checkboxes do not limit app loading.
- Use Desktop OAuth, PKCE, loopback callback, calendar.events.readonly and calendar.calendarlist.readonly. An older event-only grant requires renewed consent without re-entering the Desktop client. Store client credentials and refresh session in Windows Credential Manager, access tokens in memory, and event snapshots with current-user DPAPI encryption. Users create their own Google Cloud Desktop client.
- Read calendar-list and event pagination, keep event IDs distinct per source calendar, and invalidate the former primary-only cache. A missing permission or failed refresh must not be presented as a verified empty day.
- Render loading, empty, offline with cached events and update time, and renewed-sign-in states. Refresh asynchronously; stale month or account responses cannot replace the current view.
- Escape, outside click, or another icon click closes the panel. Its native tool-window style must not add a running-app indicator.
- The 688×380 logical panel places the month grid on the left and selected-day meetings on the right. Separate event cards show time, a two-line title and source calendar; long agendas scroll.
- The gear opens a separate owned preferences dialog. The Calendars tab leads to connection status and account actions in the main flyout.
- Google client fields are another page of the same reusable tool window. No nested modal dialogs; repeated setup reveals the existing editor and preserves unsaved input when hidden.
- Read the event's popup reminder overrides or calendar defaults; disabled and email-only reminders do not animate. A subtle 1.8-second accent over the pinned icon persists until icon activation, with encrypted pending state across restarts. It must not steal focus, rewrite the icon cache or add a running-app indicator. Windows reduced motion and high contrast use a static accent.
- Reminder synchronization runs every two minutes independently of the month the user browses. All-day reminder times follow the source calendar's time zone. Reminder state and snapshots use current-user DPAPI.
- Background startup must never open the calendar panel or browser.
- Date and month grid work offline without an account. Google data requires a network connection for refresh; retained snapshots remain available offline. No event editing or invitations.
- Card hover, tooltip and pointer activation share the visible rounded bounds; gaps are inactive. Delayed tooltips preserve flyout focus. A separate header close button hides the flyout without exiting the background updater.
- An original soft two-note chime, synthesized locally as 1.1-second PCM audio, plays once at pulse activation, including preview; animation frames do not repeat it.
- Full exit stops date updates; startup is an explicit user choice.
- Version 0.6 extends the same flyout with a separate Meet action on each eligible card; the rest of the card still opens its Google Calendar event. Support structured conference links and a valid Meet URL in the location field. Alt+Enter opens Meet from a selected card.
- Offer one-time reminders 5, 2 or 1 minute before the displayed meeting. Protect the selected deadline with DPAPI. Reconcile cancellations only against verified data for that calendar and date range.
- Display the next timed meeting, including an ongoing one, from the background agenda independently of the browsed month. Refresh the countdown without repainting event cards.
- A Day/Week toggle displays seven days from the selected date, including events beyond the month grid. Mark overlapping timed meetings, exclude adjacent intervals and duplicate copies of one instance.
- Calendar choices and local source colors affect days, cards, the next meeting and reminders consistently. Include calendars without events in the selection list; calendar settings reset on successful account replacement or disconnection.
- Three original sounds, local volume, mute and manual preview live under preferences. Quiet hours silence audio while keeping visual attention; overnight intervals are supported, and equal endpoints mean silence all day. Manual audio preview is explicit and bypasses the schedule.
- Privacy masks meeting and calendar names in cards, tooltip/accessibility text, the next-meeting label and taskbar tooltip. Apply saved preferences immediately; calendar names in preference selection are also masked while privacy is enabled.
- Pulse intensity has three levels while respecting Windows motion/contrast settings. An optional non-activating taskbar tooltip shows the next meeting; it must not cover the pinned icon, steal focus or create an application indicator.
- Preferences use a separate current-user DPAPI file. Save applies the draft and Escape cancels editing. Keep the dialog open during a reminder preview.
- Version 0.6.3 shows only events whose end is after the live clock, keeping ongoing meetings until their end. Remove completed events from day/week cards, counts and dots locally at the next end boundary, without waiting for the network. For a confirmed empty Today day view display exactly: «На сегодня митов больше нет, приятного вечера». Connection, loading and error states retain their messages.
- Header Google Calendar navigation uses an authored calendar icon beside the settings gear and close icon. It opens the site and dismisses the flyout without exiting the updater. The next-meeting line starts 12 logical pixels below the month grid with an additional left inset.
- Agenda scrolling accumulates precision-wheel deltas, batches native redraw and works under the pointer without moving keyboard focus. Preserve card hit boundaries, tooltip stability and scroll position during unchanged refreshes.

## Calendar/weather mode — 0.8.1

The calendar/weather mode developed on codex/weather-date-prototype is included in main from 0.8.1. It retains the opt-in 160 × 44 logical-pixel date button beside weather on the primary horizontal Windows taskbar and the original pinned weekday/day icon as a backup. Render a full-color authored calendar with warm-white paper, red header, silver bindings and a 2 × 3 grid with one red cell, plus two lines of Russian date/weekday text in the existing Segoe UI and theme palette. Use a non-activating layered tool window with a transparent clickable rounded interior and restrained hover fill.

Exact shell AutomationIds locate weather without reading application titles or accessible names; hide when weather/space/taskbar exposure is unavailable. Do not change Explorer, system widgets or taskbar settings. Click acknowledges reminders and toggles the existing calendar; Google reads, OAuth, sound and snooze remain shared. A nonsecret local flag persists --weather-on/off; installed Enable/DisableWeatherPrototype.cmd commands enable and roll back this mode. Clean installs default off. Prototype evidence and unverified platform cases are recorded separately in WEATHER_PROTOTYPE.md and DESIGN.md.

Preferences open in an owned 720 × 460 logical-pixel dialog with eight tabs. Fit the outer frame within the work area, wrap narrow tab rows and keep Save outside the scrolling viewport.

Use event reminders by default and offer local 5, 2 or 1 minute overrides. Fixed timing covers timed events even without Google popup rules; all-day timing stays with Google. Timing changes preserve pending/snoozed state, avoid retroactive cached-deadline replay and never write Google events. Existing snooze/audio/quiet rules remain.

Use one compact full-widget hover tooltip: 40ms observation, 650ms dwell, next meeting or localized date fallback, max300px/two lines, fixed above text x+46 with6px gap. No pointer drift, animation or class shadow. Widget reminders use fully opaque macOS Dock-inspired three-hop ballistic motion and a pause in2.6s; strength16/24/30px, second42%,third14%. Add28px transparent headroom only during active motion, keeping text and base hit area fixed. Reduced motion is static; pinned fallback is an outline without a dot.

Payday badge is enabled by default: two monthly dates15 and1, editable1–31 or one payment per month. Calculate local calendar days to next non-past payment, include today, clamp short months and do not shift weekends. The optional112×44 badge at216,12 uses an authored money bag and localized countdown beside today's date; this is a local user schedule, not financial account data.

Version 0.8.0 adds own weather to the right of the preserved date half: combined320×44logical, date160left, divider166, weathericon179/9/30, temperature and city/status218/6 and218/22. Disabling own weather returns160px date-only beside native Windows weather, with standalone-left fallback until that system widget is enabled. Mode changes clear placement and reject stale old-width results. Enable own weather by default but leave city unset; manual city search and region/country selection is required, with Save persistence. No geolocation/APIkey/default-city guessing. The weather HTTP handler uses TLS1.2 with ordinary certificate validation, without changing Google or global security configuration.

Open-Meteo current and three-day data use Celsius/m/s,15-minute refresh,5-minute retry,12-second timeout, bounded responses and coordinate-keyed current-user DPAPI cache. Flag failure/45-minute age as stale and limit display to24hours; old-city responses cannot replace current selection. Weather opens same-HWND688×380details with feels-like/wind/humidity/forecast/update status, four Back/city-settings/Yandex Weather/Data:Open-Meteo actions. Yandex opens a coordinate-based browser URL only after user action and stays disabled without a city; no Yandex API/key integration. Open-Meteo remains the data provider. Weather click never acknowledges meeting reminders; date click does and selects calendar on the first click even after weather details were hidden. Use explicit selected-page state; repeat date click closes.

Support independent safe-left primary-horizontal placement when Windows weather is absent; prefer adjacent placement when available, then scan for free space and restore a regular taskbar button if no icon is pinned and no gap fits. On own-weather mode changes saved while the widget is enabled, open Windows taskbar settings and show a mode hint. The user enables Windows Widgets for native weather/date-right or disables them for own weather. The application never automatically writes the protected setting or modifies/restarts Explorer. One-off system setting changes require their own recorded execution evidence. Use vivid authored sun/moon/cloud/rain/snow/thunder colors with theme-specific outlines and system ink in High Contrast. Validate clicks against the actual presented layered frame size during active reminder headroom. Preserve calendar, Google/OAuth, reminder timing, snooze, opaque Dock motion, language and payday behavior.

## Brand commitments

The flyout fades in place over 200 ms. Closing is immediate. Reduced motion and High Contrast use immediate transitions.

The calendar footer offers a one-time repeat for the nearest meeting with a current or recently acknowledged reminder. The 5, 2 and 1 minute choices are measured before the meeting starts. Only future deadlines are selectable. The choice survives restart and leaves global preferences intact.

Meeting dismissal extends the former read-only scope only after explicit consent. Each ongoing/future card has a small top-left cross and Delete shortcut. Both open a confirmation inside the same tool window; Cancel is initially focused. Local hiding filters day/week cards, date dots, next meeting and reminders via encrypted preferences, clears pending/acknowledged/snoozed attention, and persists across restart. Account replacement/disconnection clears these choices. Only the selected expanded instance is affected. An optional checked RSVP control declines a self invitation in the primary calendar when write permission is already granted; organizers and shared copies remain local-only. Existing read-only grants stay read-only. An explicit permission action requests calendar.events plus calendar-list read access, then requires selecting and confirming the meeting again. Use a fresh event GET, validate self/organizer/start, and PATCH only the selected ID with attendeesOmitted=true, self declined, sendUpdates=all and If-Match when available. Failed RSVP stays on confirmation with recovery instead of falsely claiming success. Google-declined self invitations are filtered locally as well. Never delete or cancel the organizer's event.

The macOS reference concerns the date icon. The user now prefers a large two-letter weekday instead of the month above the day number. Preserve readability at taskbar icon sizes.
