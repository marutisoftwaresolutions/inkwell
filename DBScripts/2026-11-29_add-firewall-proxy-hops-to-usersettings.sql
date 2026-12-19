-- DBScripts/2026-11-29_add-firewall-proxy-hops-to-usersettings.sql
-- Change: Added FirewallProxyHops to the UserSettings model: how many trusted proxies sit in front of
--         the site. With "trust proxy headers" on, the IP firewall takes the visitor's address from
--         X-Forwarded-For counted from the right by this number (1 = the last entry, the one the
--         nearest proxy added). Before this the first entry was read, which a visitor can set
--         themselves behind any proxy that appends to the header.
-- Schema impact: NONE - stored in Settings.JsonPayload (the UserSettings JSON blob), no column or
--                table change.
-- Default: 1. A site that never saved the field reads 1. A site behind two proxies (for example a
--          CDN and a local reverse proxy) sets 2 under Admin -> Security.
-- Action required: None for a site behind no proxy, behind Cloudflare alone, or behind one reverse
--                  proxy. A site that trusts proxy headers and sits behind more than one proxy must
--                  set the number, or the firewall will see the outer proxy's address as the visitor.

PRINT 'No schema migration required for this change (UserSettings JSON blob only).';
