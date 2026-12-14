// Standalone reader linked only with the pinned upstream Zano TESTNET
// libraries. Verify the committed bytes, not a new random coinbase.
#include "currency_core/currency_format_utils.h"
#include "currency_core/basic_pow_helpers.h"
#include "../release/fixtures/zano-pow-vectors.h"
#include "currency_core/difficulty.h"
#include <iostream>

int main(int argc, char** argv)
{
    using namespace currency;
    using namespace epee::string_tools;
    if(argc == 2 && std::string(argv[1]) == "--epoch-proofs")
    {
        // Deterministic work inputs around the first ProgPoWZ epoch switch.
        // Confirm both proof and integer boundary with upstream, not Miningcore.
        const auto header = crypto::cn_fast_hash("epoch", 5);
        for(unsigned height : {29999u, 30000u})
        {
            uint64_t nonce = 0;
            crypto::hash hash{};
            do
            {
                if(++nonce > 8192) return 3;
                hash = get_block_longhash(height, header, nonce);
            } while(!check_hash(hash, 256));
            std::cout << "EPOCH " << height << " " << ethash_height_to_epoch(height) << " "
                      << epee::string_tools::pod_to_hex(header) << " " << nonce << " "
                      << epee::string_tools::pod_to_hex(hash) << std::endl;
        }
    }
    std::cout << "TESTNET genesis " << epee::string_tools::pod_to_hex(get_genesis_hash()) << std::endl;
    for(const auto& v : zano_vectors)
    {
        blobdata bytes;
        block b{};
        if(!parse_hexstr_to_binbuff(std::string(v.block), bytes) ||
           !parse_and_validate_block_from_blob(bytes, b) || block_to_blob(b) != bytes ||
           get_block_height(b) != v.height || b.prev_id != crypto::cn_fast_hash("parent", 6) ||
           epee::string_tools::pod_to_hex(get_block_header_mining_hash(b)) != v.header ||
           epee::string_tools::pod_to_hex(get_block_hash(b)) != v.id)
            return 1;
        // These committed coinbases predate the generator's tx0/tx1/tx2
        // correction. Verify the original three-byte inputs independently.
        const char* labels[] = {"tx0", "x01", "012"};
        const size_t count = v.height == 1052 ? 2 : v.height == 500002 ? 3 : 0;
        if(b.tx_hashes.size() != count)
            return 4;
        for(size_t i = 0; i < count; ++i)
            if(b.tx_hashes[i] != crypto::cn_fast_hash(labels[i], 3))
                return 5;
        b.nonce = 0x0102030405060708ULL;
        if(epee::string_tools::pod_to_hex(get_block_hash(b)) != v.changedId ||
           epee::string_tools::pod_to_hex(get_block_header_mining_hash(b)) != v.header)
            return 2;
        std::cout << "Verified " << v.height << " with " << b.tx_hashes.size()
                  << " ordinary transaction hashes" << std::endl;
    }
}
