"""Provision Mayan EDMS for Genesis (ADR-0059).

Runs inside the Mayan image as a one-shot `mayan-setup` job with Mayan's own database and
media settings (DJANGO_SETTINGS_MODULE=mayan.settings.production). Mayan supports a single
authentication backend and Keycloak OIDC is the primary one, so password REST logins are not
available: this job uses the Django ORM directly, with no admin password or HTTP call, and
writes the service identity's DRF API token to a shared secret file (never printed, never in
logs or the repository).

It creates the least-privilege `genesis-service` user/group/role: only that role holds the
global document permissions Genesis needs. Routine Mayan users (administrators included) get
none of them and no per-object grant on Genesis-owned documents; Mayan-native document access
is granted per object through ACLs. The one exception is opt-in: EGX_MAYAN_SHARE_SIGNED_COPIES
lets every Mayan user read Signed Copies. Idempotent: re-running syncs the role permissions and
keeps the API token, because a Genesis elsewhere holds a copy of it. EGX_MAYAN_ROTATE_TOKEN=true
replaces the token.
"""
import os
import sys
import tempfile

TOKEN_FILE = os.environ.get("MAYAN_TOKEN_FILE", "/run/egx/mayan/service-token")
SERVICE_USER = os.environ.get("MAYAN_SERVICE_USERNAME", "genesis-service")
SERVICE_ROLE = "genesis-service"
SERVICE_GROUP = "genesis-service"
SERVICE_EMAIL = "genesis-service@egx.local"

# Least privilege for Genesis: create/upload documents, read files/previews/versions/OCR,
# metadata, tags, GPG signature state, search, and manage its own document types/metadata.
SERVICE_PERMISSIONS = [
    "documents_types.document_type_create",
    "documents_types.document_type_edit",
    "documents_types.document_type_view",
    "metadata_setup.metadata_type_create",
    "metadata_setup.metadata_type_edit",
    "metadata_setup.metadata_type_view",
    "metadata.metadata_document_add",
    "metadata.metadata_document_view",
    "tags.tag_view",
    "sources_setup.sources_setup_view",
    "documents.document_create",
    "documents.document_view",
    "documents.document_file_view",
    "documents.document_version_view",
    "document_downloads.document_file_download",
    "document_parsing.content_view",
    "ocr.ocr_content_view",
    "document_signatures.document_version_signature_view",
    "acls.acl_view",
]


def fail(message):
    print("mayan-setup: " + message, file=sys.stderr)
    sys.exit(1)


def write_secret(path, value):
    directory = os.path.dirname(path)
    os.makedirs(directory, exist_ok=True)
    handle, temp = tempfile.mkstemp(dir=directory)
    try:
        os.fchmod(handle, 0o644)  # mounted shared volume read by the Genesis api/worker user
        with os.fdopen(handle, "w", encoding="utf-8") as stream:
            stream.write(value)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temp, path)
    except Exception:
        try:
            os.unlink(temp)
        except OSError:
            pass
        raise


def main():
    os.environ.setdefault("DJANGO_SETTINGS_MODULE", "mayan.settings.production")
    import warnings

    warnings.filterwarnings("ignore", category=RuntimeWarning)
    import django

    django.setup()

    from django.contrib.auth.models import Group, User
    from mayan.apps.autoadmin.models import AutoAdminSingleton
    from mayan.apps.permissions.models import Role, StoredPermission
    from rest_framework.authtoken.models import Token

    # Mayan's install banner shows the bootstrap admin password in plaintext on the login
    # page while this singleton row exists (and stores it in the database). The operator's
    # account stays; the banner row is removed so no password is displayed or stored there.
    AutoAdminSingleton.objects.all().delete()

    role, _ = Role.objects.get_or_create(label=SERVICE_ROLE)
    wanted = []
    for pk in SERVICE_PERMISSIONS:
        namespace, name = pk.split(".", 1)
        try:
            wanted.append(StoredPermission.objects.get(namespace=namespace, name=name))
        except StoredPermission.DoesNotExist:
            fail("permission %s does not exist in this Mayan release" % pk)
    role.permissions.set(wanted)

    group, _ = Group.objects.get_or_create(name=SERVICE_GROUP)
    role.groups.add(group)

    user, created = User.objects.get_or_create(
        username=SERVICE_USER,
        defaults={"email": SERVICE_EMAIL, "is_active": True},
    )
    user.is_active = True
    user.is_staff = False
    user.is_superuser = False
    if created or user.has_usable_password():
        user.set_unusable_password()
    user.save()
    user.groups.add(group)

    if os.environ.get("EGX_MAYAN_ROTATE_TOKEN", "").lower() == "true":
        Token.objects.filter(user=user).delete()
    token, _ = Token.objects.get_or_create(user=user)
    write_secret(TOKEN_FILE, token.key + "\n")

    from egx_mayan_overlay import signed_copies

    shared = signed_copies.sync()
    if signed_copies.enabled():
        print("mayan-setup: %d Signed Copies are open to every Mayan user" % shared)
    print("mayan-setup: done (%s, %d permissions, token written)" % (SERVICE_USER, len(wanted)))


if __name__ == "__main__":
    main()
