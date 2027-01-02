from django.apps import AppConfig


class EgxMayanOverlayConfig(AppConfig):
    name = 'egx_mayan_overlay'
    verbose_name = 'EGX Genesis overlay'
    # Mayan's MayanAppDirectoriesFinder only collects static files for apps that opt in.
    has_static_media = True

    def ready(self):
        from . import signed_copies

        if not signed_copies.enabled():
            return

        from django.contrib.auth import get_user_model
        from django.db.models.signals import post_save

        from mayan.apps.documents.models import Document

        post_save.connect(
            signed_copies.on_document_saved, dispatch_uid='egx_share_signed_copy', sender=Document
        )
        post_save.connect(
            signed_copies.on_user_saved, dispatch_uid='egx_signed_copy_reader',
            sender=get_user_model()
        )
