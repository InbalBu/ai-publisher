<?php
/**
 * Plugin Name: Mekomon AI Bridge
 * Description: Exposes the Yoast SEO meta keys the publisher app needs to write, plus a focus-keyword uniqueness check, over the REST API. Nothing else. Install as a must-use plugin (copy to wp-content/mu-plugins/).
 * Version: 1.2.0
 */

if (!defined('ABSPATH')) {
    exit;
}

add_action('init', function () {
    $keys = [
        '_yoast_wpseo_title',
        '_yoast_wpseo_metadesc',
        '_yoast_wpseo_focuskw',
        // Pins the exact Facebook/WhatsApp (Open Graph) share-preview image to
        // the post's featured image instead of relying on Yoast's automatic
        // fallback, which is what went missing on the post that shared with
        // no preview.
        '_yoast_wpseo_opengraph-image',
        '_yoast_wpseo_opengraph-image-id',
    ];

    foreach ($keys as $key) {
        register_post_meta('post', $key, [
            'type' => 'string',
            'single' => true,
            'show_in_rest' => true,
            'sanitize_callback' => 'sanitize_text_field',
            'auth_callback' => function () {
                return current_user_can('edit_posts');
            },
        ]);
    }
});

// Lets the publisher app check, before publishing, whether a candidate focus
// keyword is already used on another article. The Yoast meta itself is not
// otherwise queryable by value over the default REST API (only by post ID),
// so this reads straight from postmeta instead.
add_action('rest_api_init', function () {
    register_rest_route('mekomon/v1', '/focuskw-exists', [
        'methods' => 'GET',
        'permission_callback' => function () {
            return current_user_can('edit_posts');
        },
        'args' => [
            'kw' => [
                'required' => true,
                'type' => 'string',
            ],
        ],
        'callback' => function (WP_REST_Request $request) {
            global $wpdb;

            $keyword = trim((string) $request->get_param('kw'));
            if ($keyword === '') {
                return new WP_REST_Response(['exists' => false], 200);
            }

            $existingPostId = $wpdb->get_var($wpdb->prepare(
                "SELECT post_id FROM {$wpdb->postmeta} WHERE meta_key = '_yoast_wpseo_focuskw' AND meta_value = %s LIMIT 1",
                $keyword
            ));

            return new WP_REST_Response(['exists' => $existingPostId !== null], 200);
        },
    ]);
});
