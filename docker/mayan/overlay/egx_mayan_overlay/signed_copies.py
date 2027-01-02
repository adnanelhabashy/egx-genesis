"""Optional: let every Mayan user open the Signed Copies Genesis publishes.

ADR-0059 keeps Genesis documents closed to Mayan users, so this is off unless
EGX_MAYAN_SHARE_SIGNED_COPIES is true. It grants view and download on each Signed Copy, never
on the original Attachments. Setup calls `sync`, so switching it off also removes the grants.
"""
import os

GROUP = ROLE = 'genesis-signed-copy-readers'
# Genesis names a Signed Copy `genesis-signed-<task>-<outcome>` (Records, Signatures.cs).
LABEL_PREFIX = 'genesis-signed-'
TYPE_PREFIX = 'Genesis '


def enabled():
    return os.environ.get('EGX_MAYAN_SHARE_SIGNED_COPIES', '').strip().lower() == 'true'


def service_username():
    return os.environ.get('MAYAN_SERVICE_USERNAME', 'genesis-service')


def _permissions():
    from mayan.apps.document_downloads.permissions import permission_document_file_download
    from mayan.apps.documents.permissions import (
        permission_document_file_view, permission_document_version_view, permission_document_view
    )

    return (
        permission_document_view, permission_document_file_view,
        permission_document_version_view, permission_document_file_download
    )


def _role():
    from django.contrib.auth.models import Group
    from mayan.apps.permissions.models import Role

    group, _ = Group.objects.get_or_create(name=GROUP)
    role, _ = Role.objects.get_or_create(label=ROLE)
    role.groups.add(group)
    return group, role


def share(document):
    from mayan.apps.acls.models import AccessControlList

    _, role = _role()
    for permission in _permissions():
        AccessControlList.objects.grant(obj=document, permission=permission, role=role)


def on_document_saved(sender, instance, created, **kwargs):
    if (created and instance.label.startswith(LABEL_PREFIX)
            and instance.document_type.label.startswith(TYPE_PREFIX)):
        share(document=instance)


def on_user_saved(sender, instance, created, **kwargs):
    # Keycloak users get their Mayan account on first login.
    if created and instance.username != service_username():
        group, _ = _role()
        instance.groups.add(group)


def sync():
    """Bring existing users and Signed Copies in line with the setting."""
    from django.contrib.auth import get_user_model
    from django.contrib.auth.models import Group
    from mayan.apps.documents.models import Document
    from mayan.apps.permissions.models import Role

    if not enabled():
        # Deleting the role deletes its access entries.
        Role.objects.filter(label=ROLE).delete()
        Group.objects.filter(name=GROUP).delete()
        return 0

    group, _ = _role()
    for user in get_user_model().objects.exclude(username=service_username()):
        user.groups.add(group)
    documents = Document.objects.filter(
        document_type__label__startswith=TYPE_PREFIX, label__startswith=LABEL_PREFIX
    )
    for document in documents:
        share(document=document)
    return len(documents)
